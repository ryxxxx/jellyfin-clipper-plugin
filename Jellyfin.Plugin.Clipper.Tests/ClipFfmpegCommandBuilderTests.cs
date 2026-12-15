using Jellyfin.Plugin.Clipper.Models;
using Jellyfin.Plugin.Clipper.Services;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public class ClipFfmpegCommandBuilderTests
{
    private readonly ClipFfmpegCommandBuilder _builder = new();

    [Fact]
    public void ComputeHybridSeek_WhenStartAtLeastThreeSeconds_UsesThreeSecondCoarseLead()
    {
        var timing = ClipFfmpegCommandBuilder.ComputeHybridSeek(125.5, 140.5);

        Assert.Equal(122.5, timing.CoarseSeekSeconds, precision: 6);
        Assert.Equal(3.0, timing.FineTrimStartSeconds, precision: 6);
        Assert.Equal(15.0, timing.DurationSeconds, precision: 6);
        Assert.Equal(20.0, timing.InputReadDurationSeconds, precision: 6);
    }

    [Fact]
    public void ComputeHybridSeek_WhenStartLessThanThreeSeconds_ClampsCoarseSeekToZero()
    {
        var timing = ClipFfmpegCommandBuilder.ComputeHybridSeek(1.25, 6.25);

        Assert.Equal(0.0, timing.CoarseSeekSeconds, precision: 6);
        Assert.Equal(1.25, timing.FineTrimStartSeconds, precision: 6);
        Assert.Equal(5.0, timing.DurationSeconds, precision: 6);
        Assert.Equal(8.25, timing.InputReadDurationSeconds, precision: 6);
    }

    [Theory]
    [InlineData(-1.0, 5.0)]
    [InlineData(10.0, 10.0)]
    [InlineData(12.0, 8.0)]
    [InlineData(double.NaN, 5.0)]
    [InlineData(0.0, double.PositiveInfinity)]
    public void ComputeHybridSeek_InvalidBounds_Throws(double start, double end)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClipFfmpegCommandBuilder.ComputeHybridSeek(start, end));
    }

    [Fact]
    public void BuildMp4Arguments_WithTextSubtitleAndCrop_ProducesExpectedHybridSeekAndFilterOrder()
    {
        var request = new ClipRenderRequest
        {
            ClipId = Guid.NewGuid(),
            OwnerUserId = Guid.NewGuid(),
            ItemId = Guid.NewGuid(),
            SourceVideoPath = "/media/movies/Inception (2010).mkv",
            SourceWidth = 1920,
            SourceHeight = 1080,
            StartSeconds = 100.0,
            EndSeconds = 115.0,
            Format = ClipFormat.Mp4,
            TargetHeight = 720,
            AudioStreamIndex = 2,
            HasAudio = true,
            Subtitle = new ResolvedSubtitleTrack
            {
                StreamIndex = 4,
                Kind = SubtitleKind.TextEmbedded,
                Codec = "subrip"
            },
            CropBlackBars = true,
            OutputFilePath = "/cache/clipper/clip.mp4",
            TempDirectory = "/cache/clipper",
            DownloadFileName = "Inception_00-01-40.mp4"
        };

        var crop = new CropRect(1920, 800, 0, 140);
        var assPath = "/cache/clipper/abc_sub.ass";

        var args = _builder.BuildMp4Arguments(request, assPath, crop);

        // Verify -ss and -t appear BEFORE -i
        var ssIdx = IndexOf(args, "-ss");
        var tIdx = IndexOf(args, "-t");
        var iIdx = IndexOf(args, "-i");
        Assert.True(ssIdx > 0 && ssIdx < iIdx);
        Assert.True(tIdx > 0 && tIdx < iIdx);
        Assert.Equal("97.000", args[ssIdx + 1]);
        Assert.Equal("20.000", args[tIdx + 1]);
        Assert.Equal("/media/movies/Inception (2010).mkv", args[iIdx + 1]);

        // Verify filter_complex ordering: trim -> setpts -> crop -> scale -> ass, plus matching audio atrim/asetpts
        var fc = args[IndexOf(args, "-filter_complex") + 1];
        var trimPos = fc.IndexOf("trim=start=3.000:duration=15.000,setpts=PTS-STARTPTS", StringComparison.Ordinal);
        var cropPos = fc.IndexOf("crop=1920:800:0:140", StringComparison.Ordinal);
        var scalePos = fc.IndexOf("scale=", StringComparison.Ordinal);
        var assPos = fc.IndexOf("ass=filename='/cache/clipper/abc_sub.ass'", StringComparison.Ordinal);
        var audioPos = fc.IndexOf("[0:2]atrim=start=3.000:duration=15.000,asetpts=PTS-STARTPTS[a]", StringComparison.Ordinal);

        Assert.True(trimPos >= 0);
        Assert.True(cropPos > trimPos);
        Assert.True(scalePos > cropPos);
        Assert.True(assPos > scalePos);
        Assert.True(audioPos > assPos);

        // Verify MP4 encoder settings & bounded thread usage
        Assert.Contains("-threads", args);
        Assert.Contains("-filter_complex_threads", args);
        Assert.Contains("libx264", args);
        Assert.Contains("veryfast", args);
        Assert.Contains("21", args);
        Assert.Contains("yuv420p", args);
        Assert.Contains("+faststart", args);
        Assert.Contains("aac", args);
        Assert.Contains("128k", args);
        Assert.Contains("2", args);
        Assert.Equal("/cache/clipper/clip.mp4", args[^1]);
    }

    [Fact]
    public void BuildMp4Arguments_WithImageSubtitle_OverlaysBeforeTrim()
    {
        var request = new ClipRenderRequest
        {
            ClipId = Guid.NewGuid(),
            OwnerUserId = Guid.NewGuid(),
            ItemId = Guid.NewGuid(),
            SourceVideoPath = "/media/movie.mkv",
            StartSeconds = 50.0,
            EndSeconds = 60.0,
            Format = ClipFormat.Mp4,
            TargetHeight = 1080,
            HasAudio = false,
            Subtitle = new ResolvedSubtitleTrack
            {
                StreamIndex = 5,
                Kind = SubtitleKind.ImageEmbedded,
                Codec = "pgssub"
            },
            OutputFilePath = "/cache/clipper/out.mp4"
        };

        var args = _builder.BuildMp4Arguments(request, extractedAssPath: null, crop: null);
        var fc = args[IndexOf(args, "-filter_complex") + 1];

        var overlayPos = fc.IndexOf("[0:v:0][0:5]overlay=eof_action=pass,", StringComparison.Ordinal);
        var trimPos = fc.IndexOf("trim=start=3.000:duration=10.000,setpts=PTS-STARTPTS", StringComparison.Ordinal);

        Assert.True(overlayPos == 0);
        Assert.True(trimPos > overlayPos);
        Assert.DoesNotContain("atrim=", fc);
        Assert.Contains("-an", args);
    }

    [Theory]
    [InlineData(10.0, 15)]
    [InlineData(5.0, 15)]
    [InlineData(10.1, 12)]
    [InlineData(15.0, 12)]
    public void BuildGifArguments_SelectsCorrectFpsAndCapsHeightAt720p(double duration, int expectedFps)
    {
        var request = new ClipRenderRequest
        {
            ClipId = Guid.NewGuid(),
            OwnerUserId = Guid.NewGuid(),
            ItemId = Guid.NewGuid(),
            SourceVideoPath = "/media/movie.mkv",
            StartSeconds = 20.0,
            EndSeconds = 20.0 + duration,
            Format = ClipFormat.Gif,
            TargetHeight = 1080, // Must be capped to 720p for GIF
            OutputFilePath = "/cache/clipper/out.gif"
        };

        var pass1 = _builder.BuildGifPaletteArguments(request, null, null, "/cache/clipper/pal.png");
        var fc1 = pass1[IndexOf(pass1, "-filter_complex") + 1];
        Assert.Contains($"min(ih,720)", fc1);
        Assert.Contains($"fps={expectedFps},palettegen=stats_mode=diff[p]", fc1);

        var pass2 = _builder.BuildGifRenderArguments(request, null, null, "/cache/clipper/pal.png");
        var fc2 = pass2[IndexOf(pass2, "-filter_complex") + 1];
        Assert.Contains($"min(ih,720)", fc2);
        Assert.Contains($"fps={expectedFps}[v];[v][1:v]paletteuse=dither=bayer:bayer_scale=3[out]", fc2);
        Assert.Contains("/cache/clipper/pal.png", pass2);
        Assert.Contains("-loop", pass2);
        Assert.Contains("-an", pass2);
    }

    [Fact]
    public void BuildTextSubtitleExtractionArguments_HandlesExternalAndEmbeddedSources()
    {
        var extReq = new ClipRenderRequest
        {
            SourceVideoPath = "/media/movie.mkv",
            StartSeconds = 42.5,
            EndSeconds = 52.5,
            Subtitle = new ResolvedSubtitleTrack
            {
                StreamIndex = 3,
                Kind = SubtitleKind.TextExternal,
                ExternalPath = "/media/movie.en.srt",
                Codec = "srt"
            }
        };

        var extArgs = _builder.BuildTextSubtitleExtractionArguments(extReq, "/cache/clipper/sub.ass");
        Assert.Equal("42.500", extArgs[IndexOf(extArgs, "-ss") + 1]);
        Assert.Equal("10.000", extArgs[IndexOf(extArgs, "-t") + 1]);
        Assert.Equal("/media/movie.en.srt", extArgs[IndexOf(extArgs, "-i") + 1]);
        Assert.DoesNotContain("-map", extArgs);

        var embReq = new ClipRenderRequest
        {
            SourceVideoPath = "/media/movie.mkv",
            StartSeconds = 42.5,
            EndSeconds = 52.5,
            Subtitle = new ResolvedSubtitleTrack
            {
                StreamIndex = 4,
                Kind = SubtitleKind.TextEmbedded,
                Codec = "subrip"
            }
        };

        var embArgs = _builder.BuildTextSubtitleExtractionArguments(embReq, "/cache/clipper/sub.ass");
        Assert.Equal("/media/movie.mkv", embArgs[IndexOf(embArgs, "-i") + 1]);
        Assert.Equal("0:4", embArgs[IndexOf(embArgs, "-map") + 1]);
        Assert.Contains("-vn", embArgs);
        Assert.Contains("-an", embArgs);
    }

    [Fact]
    public void NormalizeExtractedAssContent_ClampsNegativeOverlapStartAndDropsPreClipLines()
    {
        var raw = string.Join("\n",
        [
            "[Events]",
            "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text",
            "Dialogue: 0,0:00:-4.-00,0:00:-1.-00,Default,,0,0,0,,Ended before clip",
            "Dialogue: 0,0:00:-1.-50,0:00:01.50,Default,,0,0,0,,Overlap line",
            "Dialogue: 0,0:00:02.50,0:00:05.00,Default,,0,0,0,,Exact line"
        ]);

        var normalized = ClipFfmpegCommandBuilder.NormalizeExtractedAssContent(raw);

        Assert.DoesNotContain("Ended before clip", normalized);
        Assert.Contains("Dialogue: 0,0:00:00.00,0:00:01.50,Default,,0,0,0,,Overlap line", normalized);
        Assert.Contains("Dialogue: 0,0:00:02.50,0:00:05.00,Default,,0,0,0,,Exact line", normalized);
    }

    [Fact]
    public void ParseCropDetectOutput_IgnoresDarkFramesAndComputesUnion()
    {
        var stderr = string.Join("\n",
        [
            // Dark fade-in frame (<50% frame size) — MUST be ignored
            "[Parsed_cropdetect_1] x1:900 x2:960 y1:500 y2:540 w:60 h:40 x:900 y:500 crop=60:40:900:500",
            // Completely black frame — MUST be ignored
            "[Parsed_cropdetect_1] w:0 h:0 x:0 y:0 crop=0:0:0:0",
            // Two normal letterboxed frames (2.39:1 inside 1920x1080)
            "[Parsed_cropdetect_1] w:1920 h:800 x:0 y:140 crop=1920:800:0:140",
            "[Parsed_cropdetect_1] w:1920 h:804 x:0 y:138 crop=1920:804:0:138"
        ]);

        var crop = ClipFfmpegCommandBuilder.ParseCropDetectOutput(stderr, 1920, 1080);

        Assert.NotNull(crop);
        Assert.Equal(new CropRect(1920, 804, 0, 138), crop.Value);
    }

    [Fact]
    public void ParseCropDetectOutput_SkipsCropWhenFewerThanEightPixelsRemoved()
    {
        var stderr = "[Parsed_cropdetect_1] w:1916 h:1076 x:2 y:2 crop=1916:1076:2:2";
        var crop = ClipFfmpegCommandBuilder.ParseCropDetectOutput(stderr, 1920, 1080);

        Assert.Null(crop);
    }

    [Fact]
    public void ParseCropDetectOutput_ReturnsNullWhenAllFramesAreDark()
    {
        var stderr = "[Parsed_cropdetect_1] w:120 h:80 x:900 y:500 crop=120:80:900:500";
        var crop = ClipFfmpegCommandBuilder.ParseCropDetectOutput(stderr, 1920, 1080);

        Assert.Null(crop);
    }

    [Fact]
    public void BuildDownloadFileName_SanitizesTitlesAndFormatsTimestamps()
    {
        var movieFile = ClipFfmpegCommandBuilder.BuildDownloadFileName(
            "Movie: Title / Director's Cut?*",
            null,
            null,
            null,
            5025.8, // 01:23:45
            ClipFormat.Mp4);

        Assert.Equal("Movie_Title_Directors_Cut_01-23-45.mp4", movieFile);

        var epFile = ClipFfmpegCommandBuilder.BuildDownloadFileName(
            "Ozymandias",
            "Breaking Bad",
            5,
            14,
            252.2, // 00:04:12
            ClipFormat.Gif);

        Assert.Equal("Breaking_Bad_S05E14_00-04-12.gif", epFile);
    }

    [Fact]
    public void EscapeFilterFilePath_EscapesBackslashesColonsQuotesBracketsCommasAndSemicolons()
    {
        var escaped = ClipFfmpegCommandBuilder.EscapeFilterFilePath(@"C:\Jellyfin\O'Brien\[1080p]\a,b;c\clip_sub.ass");
        Assert.Equal(@"C\:/Jellyfin/O'\\\''Brien/\[1080p\]/a\,b\;c/clip_sub.ass", escaped);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(4, 2)]
    [InlineData(6, 3)]
    [InlineData(8, 4)]
    [InlineData(16, 4)]
    public void SelectFfmpegThreadCount_BoundsThreadsToAvoidStarvingJellyfinStreams(int cpus, int expectedThreads)
    {
        Assert.Equal(expectedThreads, ClipFfmpegCommandBuilder.SelectFfmpegThreadCount(cpus));
    }

    private static int IndexOf(IReadOnlyList<string> items, string value)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] == value)
            {
                return i;
            }
        }

        return -1;
    }
}
