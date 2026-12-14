using System.Diagnostics;
using Jellyfin.Plugin.Clipper.Configuration;
using Jellyfin.Plugin.Clipper.Models;
using Jellyfin.Plugin.Clipper.Services;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public class ClipRenderServiceTests : IDisposable
{
    private readonly string _workDir;

    public ClipRenderServiceTests()
    {
        _workDir = Path.Combine(Path.GetTempPath(), "clipper-render-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_workDir))
            {
                Directory.Delete(_workDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Theory]
    [InlineData("out_time_us=5500000", true, 5.5)]
    [InlineData("out_time_ms=2500000", true, 2.5)]
    [InlineData("progress=continue", false, 0.0)]
    [InlineData("out_time_us=N/A", false, 0.0)]
    public void TryParseOutTimeSeconds_ParsesFfmpegProgressLines(string line, bool expectedOk, double expectedSeconds)
    {
        var ok = ClipRenderService.TryParseOutTimeSeconds(line, out var seconds);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedSeconds, seconds, precision: 3);
        }
    }

    [Fact]
    public async Task ExecuteRenderAsync_RendersRealMp4AndGifWhenFfmpegIsAvailable()
    {
        var ffmpegPath = FindFfmpegOnPath();
        if (ffmpegPath is null)
        {
            // Skip gracefully on environments without ffmpeg installed.
            return;
        }

        // Generate a tiny 6-second letterboxed test video with audio
        var sourceVideo = Path.Combine(_workDir, "source.mkv");
        await CreateSyntheticLetterboxedVideoAsync(ffmpegPath, sourceVideo);

        var encoderMock = new Mock<IMediaEncoder>();
        encoderMock.SetupGet(e => e.EncoderPath).Returns(ffmpegPath);

        var config = new PluginConfiguration { MaxConcurrentRenders = 2, FfmpegTimeoutSeconds = 60, EnableAutoCrop = true };
        var store = new ClipStore(Path.Combine(_workDir, "cache"), () => config, TimeProvider.System, NullLogger<ClipStore>.Instance);
        using var renderService = new ClipRenderService(
            encoderMock.Object,
            store,
            new ClipFfmpegCommandBuilder(),
            () => config,
            TimeProvider.System,
            NullLogger<ClipRenderService>.Instance);

        var userId = Guid.NewGuid();

        // 1. Render MP4 with auto-crop
        Assert.True(store.TryRegisterJob(userId, Guid.NewGuid(), ClipFormat.Mp4, "Test_00-00-01.mp4", out var mp4Job, out _));
        var mp4Request = new ClipRenderRequest
        {
            ClipId = mp4Job!.ClipId,
            OwnerUserId = userId,
            ItemId = mp4Job.ItemId,
            SourceVideoPath = sourceVideo,
            SourceWidth = 320,
            SourceHeight = 240,
            StartSeconds = 1.0,
            EndSeconds = 3.5,
            Format = ClipFormat.Mp4,
            TargetHeight = 480,
            AudioStreamIndex = 1,
            HasAudio = true,
            CropBlackBars = true,
            OutputFilePath = mp4Job.FilePath,
            TempDirectory = store.CacheDirectory,
            DownloadFileName = mp4Job.DownloadFileName
        };

        await renderService.ExecuteRenderAsync(mp4Job, mp4Request);

        Assert.Equal(ClipJobStatus.Completed, mp4Job.Status);
        Assert.Equal(100, mp4Job.Progress);
        Assert.True(File.Exists(mp4Job.FilePath));
        Assert.True(new FileInfo(mp4Job.FilePath).Length > 1024);

        // 2. Render 2-pass GIF
        Assert.True(store.TryRegisterJob(userId, Guid.NewGuid(), ClipFormat.Gif, "Test_00-00-01.gif", out var gifJob, out _));
        var gifRequest = new ClipRenderRequest
        {
            ClipId = gifJob!.ClipId,
            OwnerUserId = userId,
            ItemId = gifJob.ItemId,
            SourceVideoPath = sourceVideo,
            SourceWidth = 320,
            SourceHeight = 240,
            StartSeconds = 1.5,
            EndSeconds = 3.5,
            Format = ClipFormat.Gif,
            TargetHeight = 480,
            HasAudio = false,
            CropBlackBars = false,
            OutputFilePath = gifJob.FilePath,
            TempDirectory = store.CacheDirectory,
            DownloadFileName = gifJob.DownloadFileName
        };

        await renderService.ExecuteRenderAsync(gifJob, gifRequest);

        Assert.Equal(ClipJobStatus.Completed, gifJob.Status);
        Assert.True(File.Exists(gifJob.FilePath));
        Assert.True(new FileInfo(gifJob.FilePath).Length > 1024);

        // Verify palette temp file was cleaned up
        var paletteTemp = store.GetSafeTempFilePath(gifJob.ClipId, "palette.png");
        Assert.False(File.Exists(paletteTemp));
    }

    private static string? FindFfmpegOnPath()
    {
        string[] candidates = ["/usr/lib/jellyfin-ffmpeg/ffmpeg", "/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/usr/bin/ffmpeg"];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task CreateSyntheticLetterboxedVideoAsync(string ffmpegPath, string outputPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };

        string[] args =
        [
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24:duration=6,pad=320:240:0:30:black",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
            "-map", "0:v", "-map", "1:a",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "24",
            "-c:a", "aac",
            outputPath
        ];

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg.");
        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Failed to create synthetic video: {err}");
        }
    }
}
