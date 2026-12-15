using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Clipper.Models;

namespace Jellyfin.Plugin.Clipper.Services;

/// <summary>
/// Computed hybrid-seek timing values for fast, frame-accurate FFmpeg trimming.
/// </summary>
public readonly record struct HybridSeekTiming(
    double CoarseSeekSeconds,
    double FineTrimStartSeconds,
    double DurationSeconds,
    double InputReadDurationSeconds);

/// <summary>
/// Validated crop rectangle returned by cropdetect analysis.
/// </summary>
public readonly record struct CropRect(int Width, int Height, int X, int Y)
{
    public string ToFilterExpression() =>
        FormattableString.Invariant($"crop={Width}:{Height}:{X}:{Y}");
}

/// <summary>
/// Builds deterministic, shell-free FFmpeg argument lists, timing calculations, filtergraphs, and filenames.
/// </summary>
public sealed class ClipFfmpegCommandBuilder
{
    public const double CoarseSeekLeadSeconds = 3.0;
    public const double InputReadTailBufferSeconds = 2.0;
    public const int MinCropPixelsRemoved = 8;
    public const int MaxGifHeight = 720;

    private static readonly Regex CropDetectRegex = new(
        @"crop=(?<w>\d+):(?<h>\d+):(?<x>\d+):(?<y>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AssDialogueLineRegex = new(
        @"^(?<prefix>Dialogue:\s*\d+,)(?<start>[^,]+),(?<end>[^,]+),(?<rest>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Computes hybrid-seek parameters:
    /// coarse = max(0, start - 3), fine = start - coarse, inputRead = fine + dur + 2.
    /// </summary>
    public static HybridSeekTiming ComputeHybridSeek(double startSeconds, double endSeconds)
    {
        if (double.IsNaN(startSeconds) || double.IsInfinity(startSeconds) || startSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startSeconds), "Start time must be a non-negative finite number.");
        }

        if (double.IsNaN(endSeconds) || double.IsInfinity(endSeconds) || endSeconds <= startSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(endSeconds), "End time must be greater than start time.");
        }

        var duration = endSeconds - startSeconds;
        var coarseSeek = Math.Max(0.0, startSeconds - CoarseSeekLeadSeconds);
        var fineTrimStart = startSeconds - coarseSeek;
        var inputReadDuration = fineTrimStart + duration + InputReadTailBufferSeconds;

        return new HybridSeekTiming(coarseSeek, fineTrimStart, duration, inputReadDuration);
    }

    /// <summary>
    /// Selects GIF target frame rate (15 fps for &lt;= 10s, 12 fps for &gt; 10s).
    /// </summary>
    public static int SelectGifFps(double durationSeconds)
    {
        return durationSeconds <= 10.0 ? 15 : 12;
    }

    /// <summary>
    /// Selects a bounded FFmpeg thread count so background clip renders do not starve active Jellyfin streams.
    /// Uses half the available logical cores, clamped to [1, 4].
    /// </summary>
    public static int SelectFfmpegThreadCount(int? processorCount = null)
    {
        var cpus = processorCount ?? Environment.ProcessorCount;
        if (cpus <= 1)
        {
            return 1;
        }

        return Math.Clamp(cpus / 2, 1, 4);
    }

    /// <summary>
    /// Builds FFmpeg arguments for a quick cropdetect probe across the selected clip window.
    /// </summary>
    public IReadOnlyList<string> BuildCropDetectArguments(
        string sourceVideoPath,
        double startSeconds,
        double durationSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceVideoPath);

        // Skip slightly past start when clip is long enough to avoid black cut-ins, sample up to 4 seconds at 2 fps.
        var probeOffset = durationSeconds > 2.5 ? Math.Min(1.0, durationSeconds * 0.2) : 0.0;
        var probeStart = Math.Max(0.0, startSeconds + probeOffset);
        var probeDuration = Math.Clamp(durationSeconds - probeOffset, 0.5, 4.0);

        var threadCount = SelectFfmpegThreadCount().ToString(CultureInfo.InvariantCulture);

        return
        [
            "-hide_banner",
            "-nostdin",
            "-threads", threadCount,
            "-ss", FormatSeconds(probeStart),
            "-t", FormatSeconds(probeDuration),
            "-i", sourceVideoPath,
            "-vf", "fps=2,cropdetect=limit=24:round=2:reset=0",
            "-an",
            "-sn",
            "-dn",
            "-f", "null",
            "-"
        ];
    }

    /// <summary>
    /// Parses FFmpeg cropdetect stderr output with safety guardrails:
    /// ignores dark/fade-to-black frames, computes union bounding box of valid frames,
    /// and returns a crop only if at least 8px are removed along width or height.
    /// </summary>
    public static CropRect? ParseCropDetectOutput(string stderr, int? sourceWidth, int? sourceHeight)
    {
        if (string.IsNullOrWhiteSpace(stderr) ||
            !sourceWidth.HasValue || sourceWidth.Value < 64 ||
            !sourceHeight.HasValue || sourceHeight.Value < 64)
        {
            return null;
        }

        var srcW = sourceWidth.Value;
        var srcH = sourceHeight.Value;
        var minValidW = (int)Math.Ceiling(srcW * 0.5);
        var minValidH = (int)Math.Ceiling(srcH * 0.5);

        var validBoxes = new List<CropRect>();

        foreach (Match match in CropDetectRegex.Matches(stderr))
        {
            if (!int.TryParse(match.Groups["w"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) ||
                !int.TryParse(match.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ||
                !int.TryParse(match.Groups["x"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ||
                !int.TryParse(match.Groups["y"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
            {
                continue;
            }

            // Reject invalid, out-of-bounds, or dark/fade-to-black frames.
            if (w <= 0 || h <= 0 || x < 0 || y < 0 || x + w > srcW || y + h > srcH)
            {
                continue;
            }

            if (w < minValidW || h < minValidH)
            {
                continue;
            }

            validBoxes.Add(new CropRect(w, h, x, y));
        }

        if (validBoxes.Count == 0)
        {
            return null;
        }

        // Union bounding box across all non-black sampled frames prevents over-cropping dark scenes.
        var minX = validBoxes.Min(b => b.X);
        var minY = validBoxes.Min(b => b.Y);
        var maxRight = validBoxes.Max(b => b.X + b.Width);
        var maxBottom = validBoxes.Max(b => b.Y + b.Height);

        // Snap to safe even coordinates/dimensions inside source bounds.
        var evenX = minX & ~1;
        var evenY = minY & ~1;
        var evenRight = Math.Min(srcW, (maxRight + 1) & ~1);
        var evenBottom = Math.Min(srcH, (maxBottom + 1) & ~1);

        var finalW = (evenRight - evenX) & ~1;
        var finalH = (evenBottom - evenY) & ~1;

        if (finalW < 64 || finalH < 64 || evenX + finalW > srcW || evenY + finalH > srcH)
        {
            return null;
        }

        var removedW = srcW - finalW;
        var removedH = srcH - finalH;

        if (removedW < MinCropPixelsRemoved && removedH < MinCropPixelsRemoved)
        {
            return null;
        }

        return new CropRect(finalW, finalH, evenX, evenY);
    }

    /// <summary>
    /// Builds FFmpeg arguments to extract a time-shifted .ass subtitle snippet starting at 0.000s.
    /// </summary>
    public IReadOnlyList<string> BuildTextSubtitleExtractionArguments(
        ClipRenderRequest request,
        string outputAssPath)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputAssPath);

        if (request.Subtitle is null ||
            request.Subtitle.Kind is not (SubtitleKind.TextEmbedded or SubtitleKind.TextExternal))
        {
            throw new InvalidOperationException("Subtitle track is not a text subtitle.");
        }

        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-nostdin",
            "-loglevel", "error",
            "-ss", FormatSeconds(request.StartSeconds),
            "-t", FormatSeconds(request.DurationSeconds)
        };

        if (request.Subtitle.Kind == SubtitleKind.TextExternal)
        {
            if (string.IsNullOrWhiteSpace(request.Subtitle.ExternalPath))
            {
                throw new InvalidOperationException("External subtitle path is missing.");
            }

            args.Add("-i");
            args.Add(request.Subtitle.ExternalPath);
        }
        else
        {
            args.Add("-i");
            args.Add(request.SourceVideoPath);
            args.Add("-map");
            args.Add(FormattableString.Invariant($"0:{request.Subtitle.StreamIndex}"));
            args.Add("-vn");
            args.Add("-an");
            args.Add("-dn");
        }

        args.Add("-c:s");
        args.Add("ass");
        args.Add(outputAssPath);

        return args;
    }

    /// <summary>
    /// Clamps negative dialogue start times emitted by FFmpeg when a subtitle event starts
    /// slightly before the clip start point, ensuring libass renders overlapping lines cleanly from 0:00:00.00.
    /// </summary>
    public static string NormalizeExtractedAssContent(string assContent)
    {
        if (string.IsNullOrEmpty(assContent))
        {
            return assContent;
        }

        var lines = assContent.Split('\n');
        var sb = new StringBuilder(assContent.Length);

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            var match = AssDialogueLineRegex.Match(line);
            if (!match.Success)
            {
                sb.AppendLine(line);
                continue;
            }

            var startToken = match.Groups["start"].Value.Trim();
            var endToken = match.Groups["end"].Value.Trim();

            // Skip lines that ended at or before 0.00s.
            if (IsNegativeOrZeroAssTimestamp(endToken))
            {
                continue;
            }

            if (startToken.Contains('-', StringComparison.Ordinal))
            {
                startToken = "0:00:00.00";
            }

            sb.Append(match.Groups["prefix"].Value)
              .Append(startToken)
              .Append(',')
              .Append(endToken)
              .Append(',')
              .AppendLine(match.Groups["rest"].Value);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds FFmpeg arguments for MP4 clip rendering (libx264 + stereo AAC + faststart).
    /// </summary>
    public IReadOnlyList<string> BuildMp4Arguments(
        ClipRenderRequest request,
        string? extractedAssPath,
        CropRect? crop)
    {
        ArgumentNullException.ThrowIfNull(request);

        var timing = ComputeHybridSeek(request.StartSeconds, request.EndSeconds);
        var videoChain = BuildVideoFilterChain(request, timing, request.TargetHeight, extractedAssPath, crop);

        var includeAudio = request.HasAudio;
        var filterComplex = new StringBuilder();
        filterComplex.Append(videoChain).Append("[v]");

        if (includeAudio)
        {
            var audioInputSpec = request.AudioStreamIndex.HasValue
                ? FormattableString.Invariant($"[0:{request.AudioStreamIndex.Value}]")
                : "[0:a:0]";

            filterComplex.Append(';')
                .Append(audioInputSpec)
                .Append(FormattableString.Invariant(
                    $"atrim=start={FormatSeconds(timing.FineTrimStartSeconds)}:duration={FormatSeconds(timing.DurationSeconds)},asetpts=PTS-STARTPTS[a]"));
        }

        var threadCount = SelectFfmpegThreadCount().ToString(CultureInfo.InvariantCulture);

        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-nostdin",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-threads", threadCount,
            "-filter_complex_threads", threadCount,
            "-ss", FormatSeconds(timing.CoarseSeekSeconds),
            "-t", FormatSeconds(timing.InputReadDurationSeconds),
            "-i", request.SourceVideoPath,
            "-filter_complex", filterComplex.ToString(),
            "-map", "[v]"
        };

        if (includeAudio)
        {
            args.Add("-map");
            args.Add("[a]");
        }
        else
        {
            args.Add("-an");
        }

        args.AddRange(
        [
            "-threads", threadCount,
            "-c:v", "libx264",
            "-preset", "veryfast",
            "-crf", "21",
            "-pix_fmt", "yuv420p",
            "-movflags", "+faststart"
        ]);

        if (includeAudio)
        {
            args.AddRange(
            [
                "-c:a", "aac",
                "-b:a", "128k",
                "-ac", "2"
            ]);
        }

        args.Add("-sn");
        args.Add("-dn");
        args.Add(request.OutputFilePath);

        return args;
    }

    /// <summary>
    /// Builds FFmpeg arguments for GIF Pass 1 (Lanczos palette generation).
    /// </summary>
    public IReadOnlyList<string> BuildGifPaletteArguments(
        ClipRenderRequest request,
        string? extractedAssPath,
        CropRect? crop,
        string palettePath)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(palettePath);

        var timing = ComputeHybridSeek(request.StartSeconds, request.EndSeconds);
        var effectiveHeight = Math.Min(request.TargetHeight, MaxGifHeight);
        var fps = SelectGifFps(timing.DurationSeconds);
        var videoChain = BuildVideoFilterChain(request, timing, effectiveHeight, extractedAssPath, crop);

        var filterComplex = FormattableString.Invariant(
            $"{videoChain},fps={fps},palettegen=stats_mode=diff[p]");

        var threadCount = SelectFfmpegThreadCount().ToString(CultureInfo.InvariantCulture);

        return
        [
            "-y",
            "-hide_banner",
            "-nostdin",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-threads", threadCount,
            "-filter_complex_threads", threadCount,
            "-ss", FormatSeconds(timing.CoarseSeekSeconds),
            "-t", FormatSeconds(timing.InputReadDurationSeconds),
            "-i", request.SourceVideoPath,
            "-filter_complex", filterComplex,
            "-map", "[p]",
            "-threads", threadCount,
            "-an",
            "-sn",
            "-dn",
            "-update", "1",
            palettePath
        ];
    }

    /// <summary>
    /// Builds FFmpeg arguments for GIF Pass 2 (paletteuse with Bayer dithering).
    /// </summary>
    public IReadOnlyList<string> BuildGifRenderArguments(
        ClipRenderRequest request,
        string? extractedAssPath,
        CropRect? crop,
        string palettePath)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(palettePath);

        var timing = ComputeHybridSeek(request.StartSeconds, request.EndSeconds);
        var effectiveHeight = Math.Min(request.TargetHeight, MaxGifHeight);
        var fps = SelectGifFps(timing.DurationSeconds);
        var videoChain = BuildVideoFilterChain(request, timing, effectiveHeight, extractedAssPath, crop);

        var filterComplex = FormattableString.Invariant(
            $"{videoChain},fps={fps}[v];[v][1:v]paletteuse=dither=bayer:bayer_scale=3[out]");

        var threadCount = SelectFfmpegThreadCount().ToString(CultureInfo.InvariantCulture);

        return
        [
            "-y",
            "-hide_banner",
            "-nostdin",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-threads", threadCount,
            "-filter_complex_threads", threadCount,
            "-ss", FormatSeconds(timing.CoarseSeekSeconds),
            "-t", FormatSeconds(timing.InputReadDurationSeconds),
            "-i", request.SourceVideoPath,
            "-i", palettePath,
            "-filter_complex", filterComplex,
            "-map", "[out]",
            "-threads", threadCount,
            "-an",
            "-sn",
            "-dn",
            "-loop", "0",
            request.OutputFilePath
        ];
    }

    /// <summary>
    /// Escapes a filesystem path for use inside single-quoted FFmpeg avfilter options (e.g. ass=filename='...').
    /// Handles both Level 1 (filtergraph) and Level 2 (av_opt_set_from_string) unescaping for \, :, ', [, ], ,, ;.
    /// </summary>
    public static string EscapeFilterFilePath(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return filePath
            .Replace("\\", "/", StringComparison.Ordinal)
            .Replace(":", "\\:", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace("'", "'\\\\\\''", StringComparison.Ordinal);
    }

    /// <summary>
    /// Generates a safe, human-readable download filename such as Movie_Title_01-23-45.mp4.
    /// </summary>
    public static string BuildDownloadFileName(
        string title,
        string? seriesName,
        int? seasonNumber,
        int? episodeNumber,
        double startSeconds,
        ClipFormat format)
    {
        var baseParts = new List<string>();

        if (!string.IsNullOrWhiteSpace(seriesName))
        {
            baseParts.Add(seriesName.Trim());
            if (seasonNumber.HasValue || episodeNumber.HasValue)
            {
                baseParts.Add(FormattableString.Invariant(
                    $"S{Math.Max(0, seasonNumber ?? 0):D2}E{Math.Max(0, episodeNumber ?? 0):D2}"));
            }
            else if (!string.IsNullOrWhiteSpace(title))
            {
                baseParts.Add(title.Trim());
            }
        }
        else if (!string.IsNullOrWhiteSpace(title))
        {
            baseParts.Add(title.Trim());
        }
        else
        {
            baseParts.Add("Clip");
        }

        var rawBase = string.Join("_", baseParts);
        var sanitized = SanitizeFileNameSegment(rawBase);
        if (string.IsNullOrEmpty(sanitized))
        {
            sanitized = "Clip";
        }

        if (sanitized.Length > 72)
        {
            sanitized = sanitized[..72].TrimEnd('_');
        }

        var ts = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(startSeconds)));
        var totalHours = (int)ts.TotalHours;
        var timeStamp = FormattableString.Invariant($"{totalHours:D2}-{ts.Minutes:D2}-{ts.Seconds:D2}");
        var ext = format == ClipFormat.Gif ? "gif" : "mp4";

        return $"{sanitized}_{timeStamp}.{ext}";
    }

    private static string BuildVideoFilterChain(
        ClipRenderRequest request,
        HybridSeekTiming timing,
        int targetHeight,
        string? extractedAssPath,
        CropRect? crop)
    {
        var sb = new StringBuilder();

        // Image subtitles (PGS/VobSub) must be composited onto the video stream BEFORE trimming so PTS match.
        if (request.Subtitle is { Kind: SubtitleKind.ImageEmbedded })
        {
            sb.Append(FormattableString.Invariant(
                $"[0:v:0][0:{request.Subtitle.StreamIndex}]overlay=eof_action=pass,"));
        }
        else
        {
            sb.Append("[0:v:0]");
        }

        sb.Append(FormattableString.Invariant(
            $"trim=start={FormatSeconds(timing.FineTrimStartSeconds)}:duration={FormatSeconds(timing.DurationSeconds)},setpts=PTS-STARTPTS"));

        if (crop.HasValue)
        {
            sb.Append(',').Append(crop.Value.ToFilterExpression());
        }

        // Preserve display aspect ratio (including anamorphic sources), never upscale above source height, keep even dims.
        sb.Append(FormattableString.Invariant(
            $",scale=w='max(2,trunc(min(ih,{targetHeight})*dar/2)*2)':h='max(2,trunc(min(ih,{targetHeight})/2)*2)':flags=lanczos,setsar=1"));

        if (!string.IsNullOrWhiteSpace(extractedAssPath))
        {
            var escapedPath = EscapeFilterFilePath(extractedAssPath);
            sb.Append(FormattableString.Invariant($",ass=filename='{escapedPath}'"));
        }

        return sb.ToString();
    }

    private static bool IsNegativeOrZeroAssTimestamp(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Contains('-', StringComparison.Ordinal))
        {
            return true;
        }

        return string.Equals(token, "0:00:00.00", StringComparison.Ordinal);
    }

    private static string SanitizeFileNameSegment(string input)
    {
        var sb = new StringBuilder(input.Length);
        var lastWasUnderscore = false;

        foreach (var ch in input)
        {
            if (char.IsLetterOrDigit(ch))
            {
                // Keep ASCII-safe characters for universal Content-Disposition compatibility.
                if (ch <= 127)
                {
                    sb.Append(ch);
                    lastWasUnderscore = false;
                }
            }
            else if (ch is ' ' or '_' or '-' or '.')
            {
                if (!lastWasUnderscore && sb.Length > 0)
                {
                    sb.Append('_');
                    lastWasUnderscore = true;
                }
            }
        }

        return sb.ToString().Trim('_');
    }

    public static string FormatSeconds(double seconds)
    {
        return seconds.ToString("0.000", CultureInfo.InvariantCulture);
    }
}
