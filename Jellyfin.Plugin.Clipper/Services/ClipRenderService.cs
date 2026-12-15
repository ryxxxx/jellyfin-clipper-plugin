using System.Diagnostics;
using System.Globalization;
using System.Text;
using Jellyfin.Plugin.Clipper.Configuration;
using Jellyfin.Plugin.Clipper.Models;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Services;

public interface IClipRenderService
{
    void EnqueueRender(ClipJobRecord job, ClipRenderRequest request);
}

/// <summary>
/// Executes FFmpeg clip and GIF rendering safely via ProcessStartInfo.ArgumentList,
/// with global SemaphoreSlim concurrency capping, strict timeouts, and stage progress tracking.
/// </summary>
public sealed class ClipRenderService : IClipRenderService, IDisposable
{
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IClipStore _clipStore;
    private readonly ClipFfmpegCommandBuilder _commandBuilder;
    private readonly Func<PluginConfiguration> _configProvider;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ClipRenderService> _logger;
    private readonly SemaphoreSlim _globalRenderSemaphore;

    public ClipRenderService(
        IMediaEncoder mediaEncoder,
        IClipStore clipStore,
        ClipFfmpegCommandBuilder commandBuilder,
        ILogger<ClipRenderService> logger)
        : this(
            mediaEncoder,
            clipStore,
            commandBuilder,
            () => Plugin.Instance?.Configuration ?? new PluginConfiguration(),
            TimeProvider.System,
            logger)
    {
    }

    public ClipRenderService(
        IMediaEncoder mediaEncoder,
        IClipStore clipStore,
        ClipFfmpegCommandBuilder commandBuilder,
        Func<PluginConfiguration> configProvider,
        TimeProvider timeProvider,
        ILogger<ClipRenderService> logger)
    {
        _mediaEncoder = mediaEncoder ?? throw new ArgumentNullException(nameof(mediaEncoder));
        _clipStore = clipStore ?? throw new ArgumentNullException(nameof(clipStore));
        _commandBuilder = commandBuilder ?? throw new ArgumentNullException(nameof(commandBuilder));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var initialConcurrency = _configProvider().EffectiveMaxConcurrentRenders;
        _globalRenderSemaphore = new SemaphoreSlim(initialConcurrency, initialConcurrency);
    }

    public void EnqueueRender(ClipJobRecord job, ClipRenderRequest request)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(request);

        _ = Task.Run(() => ExecuteRenderAsync(job, request));
    }

    internal async Task ExecuteRenderAsync(ClipJobRecord job, ClipRenderRequest request)
    {
        var acquired = false;
        var config = _configProvider();
        var timeout = TimeSpan.FromSeconds(config.EffectiveFfmpegTimeoutSeconds);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            job.CancellationSource.Token,
            timeoutCts.Token);

        var ct = linkedCts.Token;

        try
        {
            job.UpdateProgress(ClipJobStatus.Queued, "Waiting for render slot...", 2);
            await _globalRenderSemaphore.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            var ffmpegPath = _mediaEncoder.EncoderPath;
            if (string.IsNullOrWhiteSpace(ffmpegPath))
            {
                throw new InvalidOperationException("Jellyfin FFmpeg encoder path is not configured.");
            }

            // Stage 1: Optional cropdetect probe
            CropRect? detectedCrop = null;
            if (request.CropBlackBars && config.EnableAutoCrop)
            {
                job.UpdateProgress(ClipJobStatus.Probing, "Detecting black bars...", 8);
                detectedCrop = await ProbeAutoCropAsync(ffmpegPath, request, ct).ConfigureAwait(false);
            }

            // Stage 2: Extract time-shifted text subtitle (.ass) starting at 0.000s
            string? extractedAssPath = null;
            if (request.Subtitle is { Kind: SubtitleKind.TextEmbedded or SubtitleKind.TextExternal })
            {
                job.UpdateProgress(ClipJobStatus.ExtractingSubtitles, "Preparing subtitles...", 18);
                extractedAssPath = await ExtractAndNormalizeSubtitleAsync(ffmpegPath, request, ct).ConfigureAwait(false);
            }

            // Stage 3: Render MP4 or 2-pass GIF
            if (request.Format == ClipFormat.Mp4)
            {
                job.UpdateProgress(ClipJobStatus.Rendering, "Encoding MP4 clip...", 25);
                var mp4Args = _commandBuilder.BuildMp4Arguments(request, extractedAssPath, detectedCrop);
                await RunFfmpegProcessAsync(
                    ffmpegPath,
                    mp4Args,
                    request.DurationSeconds,
                    pct => job.UpdateProgress(ClipJobStatus.Rendering, "Encoding MP4 clip...", 25 + (int)Math.Round(pct * 0.72)),
                    ct).ConfigureAwait(false);
            }
            else
            {
                var palettePath = _clipStore.GetSafeTempFilePath(request.ClipId, "palette.png");

                job.UpdateProgress(ClipJobStatus.Rendering, "Generating GIF palette (Pass 1/2)...", 25);
                var paletteArgs = _commandBuilder.BuildGifPaletteArguments(request, extractedAssPath, detectedCrop, palettePath);
                await RunFfmpegProcessAsync(
                    ffmpegPath,
                    paletteArgs,
                    request.DurationSeconds,
                    pct => job.UpdateProgress(ClipJobStatus.Rendering, "Generating GIF palette (Pass 1/2)...", 25 + (int)Math.Round(pct * 0.30)),
                    ct).ConfigureAwait(false);

                job.UpdateProgress(ClipJobStatus.Rendering, "Encoding GIF (Pass 2/2)...", 56);
                var gifArgs = _commandBuilder.BuildGifRenderArguments(request, extractedAssPath, detectedCrop, palettePath);
                await RunFfmpegProcessAsync(
                    ffmpegPath,
                    gifArgs,
                    request.DurationSeconds,
                    pct => job.UpdateProgress(ClipJobStatus.Rendering, "Encoding GIF (Pass 2/2)...", 56 + (int)Math.Round(pct * 0.41)),
                    ct).ConfigureAwait(false);
            }

            if (!File.Exists(request.OutputFilePath))
            {
                throw new InvalidOperationException("FFmpeg completed without producing an output file.");
            }

            var outputInfo = new FileInfo(request.OutputFilePath);
            if (outputInfo.Length == 0)
            {
                throw new InvalidOperationException("FFmpeg produced an empty output file.");
            }

            var ttl = TimeSpan.FromMinutes(config.EffectiveCacheTtlMinutes);
            job.MarkCompleted(outputInfo.Length, _timeProvider.GetUtcNow(), ttl);
            _clipStore.CleanupExpiredAndEnforceQuota();

            _logger.LogInformation(
                "Clip {ClipId} ({Format}, {Duration:0.1}s, {SizeKb} KB) rendered for user {UserId}.",
                request.ClipId,
                request.Format,
                request.DurationSeconds,
                outputInfo.Length / 1024,
                request.OwnerUserId);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !job.CancellationSource.IsCancellationRequested)
        {
            TryDeletePartialFile(request.OutputFilePath);
            job.MarkFailed($"Clip rendering timed out after {config.EffectiveFfmpegTimeoutSeconds} seconds.", _timeProvider.GetUtcNow());
            _logger.LogWarning("Clip {ClipId} timed out after {Timeout}s.", request.ClipId, config.EffectiveFfmpegTimeoutSeconds);
        }
        catch (OperationCanceledException)
        {
            TryDeletePartialFile(request.OutputFilePath);
            job.MarkCancelled(_timeProvider.GetUtcNow());
            _logger.LogInformation("Clip {ClipId} cancelled by user {UserId}.", request.ClipId, request.OwnerUserId);
        }
        catch (Exception ex)
        {
            TryDeletePartialFile(request.OutputFilePath);
            job.MarkFailed(SanitizeUserFacingError(ex), _timeProvider.GetUtcNow());
            _logger.LogError(ex, "Clip {ClipId} render failed for user {UserId}.", request.ClipId, request.OwnerUserId);
        }
        finally
        {
            _clipStore.CleanupJobTempFiles(request.ClipId);

            if (acquired)
            {
                _globalRenderSemaphore.Release();
            }
        }
    }

    private async Task<CropRect?> ProbeAutoCropAsync(
        string ffmpegPath,
        ClipRenderRequest request,
        CancellationToken ct)
    {
        try
        {
            var probeArgs = _commandBuilder.BuildCropDetectArguments(
                request.SourceVideoPath,
                request.StartSeconds,
                request.DurationSeconds);

            var (_, stderr) = await RunFfmpegProcessAsync(
                ffmpegPath,
                probeArgs,
                request.DurationSeconds,
                onProgressPercent: null,
                ct,
                throwOnNonZeroExit: false).ConfigureAwait(false);

            var crop = ClipFfmpegCommandBuilder.ParseCropDetectOutput(
                stderr,
                request.SourceWidth,
                request.SourceHeight);

            if (crop.HasValue)
            {
                _logger.LogDebug("Clip {ClipId} auto-crop detected {Crop}.", request.ClipId, crop.Value.ToFilterExpression());
            }

            return crop;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Auto-crop is best-effort; never fail a clip because of a probe glitch.
            _logger.LogDebug(ex, "Clip {ClipId} auto-crop probe failed; continuing without crop.", request.ClipId);
            return null;
        }
    }

    private async Task<string?> ExtractAndNormalizeSubtitleAsync(
        string ffmpegPath,
        ClipRenderRequest request,
        CancellationToken ct)
    {
        var assPath = _clipStore.GetSafeTempFilePath(request.ClipId, "sub.ass");
        var extractArgs = _commandBuilder.BuildTextSubtitleExtractionArguments(request, assPath);

        await RunFfmpegProcessAsync(
            ffmpegPath,
            extractArgs,
            request.DurationSeconds,
            onProgressPercent: null,
            ct,
            throwOnNonZeroExit: true).ConfigureAwait(false);

        if (!File.Exists(assPath) || new FileInfo(assPath).Length == 0)
        {
            return null;
        }

        var rawAss = await File.ReadAllTextAsync(assPath, Encoding.UTF8, ct).ConfigureAwait(false);
        var normalizedAss = ClipFfmpegCommandBuilder.NormalizeExtractedAssContent(rawAss);
        await File.WriteAllTextAsync(assPath, normalizedAss, Encoding.UTF8, ct).ConfigureAwait(false);

        return assPath;
    }

    private static async Task<(int ExitCode, string Stderr)> RunFfmpegProcessAsync(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        double expectedDurationSeconds,
        Action<double>? onProgressPercent,
        CancellationToken ct,
        bool throwOnNonZeroExit = true)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false
        };

        // Strictly populate ArgumentList (zero shell interpolation / command injection possible).
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start FFmpeg process.");
        }

        TryLowerProcessPriority(process);

        using var cancelReg = ct.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore race where process already exited.
            }
        });

        var stderrBuilder = new StringBuilder();
        var stderrTask = Task.Run(async () =>
        {
            while (true)
            {
                var line = await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                // Cap buffered stderr to 64 KB to prevent unbounded memory growth.
                if (stderrBuilder.Length < 65536)
                {
                    stderrBuilder.AppendLine(line);
                }
            }
        }, CancellationToken.None);

        var stdoutTask = Task.Run(async () =>
        {
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (onProgressPercent is not null && expectedDurationSeconds > 0)
                {
                    if (TryParseOutTimeSeconds(line, out var renderedSeconds))
                    {
                        var pct = Math.Clamp((renderedSeconds / expectedDurationSeconds) * 100.0, 0.0, 100.0);
                        onProgressPercent(pct);
                    }
                }
            }
        }, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore.
            }

            throw;
        }

        await Task.WhenAll(stderrTask, stdoutTask).ConfigureAwait(false);

        var stderrText = stderrBuilder.ToString();
        if (throwOnNonZeroExit && process.ExitCode != 0)
        {
            var lastLine = stderrText
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault();

            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(lastLine)
                    ? $"FFmpeg exited with code {process.ExitCode}."
                    : $"FFmpeg exited with code {process.ExitCode}: {lastLine}");
        }

        return (process.ExitCode, stderrText);
    }

    private static void TryLowerProcessPriority(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
        }
        catch
        {
            // Best-effort: lowering priority may be unsupported or restricted in some containers/platforms.
        }
    }

    internal static bool TryParseOutTimeSeconds(string progressLine, out double seconds)
    {
        seconds = 0;

        if (progressLine.StartsWith("out_time_us=", StringComparison.Ordinal))
        {
            var raw = progressLine.AsSpan("out_time_us=".Length).Trim();
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
            {
                seconds = us / 1_000_000.0;
                return true;
            }
        }
        else if (progressLine.StartsWith("out_time_ms=", StringComparison.Ordinal))
        {
            var raw = progressLine.AsSpan("out_time_ms=".Length).Trim();
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
            {
                // FFmpeg's out_time_ms is famously reported in microseconds too.
                seconds = us / 1_000_000.0;
                return true;
            }
        }

        return false;
    }

    private static string SanitizeUserFacingError(Exception ex)
    {
        // Avoid exposing internal server filesystem paths in API error responses.
        if (ex is InvalidOperationException inv && inv.Message.StartsWith("FFmpeg exited", StringComparison.Ordinal))
        {
            return "FFmpeg failed to render this clip. Check server logs for details.";
        }

        return "Clip rendering failed. Check server logs for details.";
    }

    private static void TryDeletePartialFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    public void Dispose()
    {
        _globalRenderSemaphore.Dispose();
    }
}
