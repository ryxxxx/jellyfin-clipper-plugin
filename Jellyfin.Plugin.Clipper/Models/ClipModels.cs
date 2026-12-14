using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Clipper.Models;

/// <summary>
/// Supported output formats for rendered clips.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ClipFormat
{
    Mp4,
    Gif
}

/// <summary>
/// Lifecycle status of a clip render job.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ClipJobStatus
{
    Queued,
    Probing,
    ExtractingSubtitles,
    Rendering,
    Completed,
    Failed,
    Cancelled
}

/// <summary>
/// Subtitle rendering strategy based on codec type.
/// </summary>
public enum SubtitleKind
{
    None,
    TextEmbedded,
    TextExternal,
    ImageEmbedded
}

/// <summary>
/// Server limits exposed to the web player UI.
/// </summary>
public sealed class ClipServerLimitsDto
{
    public int MaxMp4DurationSeconds { get; set; }
    public int MaxGifDurationSeconds { get; set; }
    public double MinDurationSeconds { get; set; } = 0.5;
    public bool EnableAutoCrop { get; set; } = true;
    public int[] AllowedMp4Heights { get; set; } = [480, 720, 1080];
    public int[] AllowedGifHeights { get; set; } = [480, 720];
}

/// <summary>
/// Audio track metadata exposed to the web player UI.
/// </summary>
public sealed class ClipAudioStreamDto
{
    public int Index { get; set; }
    public string? Language { get; set; }
    public string DisplayTitle { get; set; } = string.Empty;
    public string? Codec { get; set; }
    public int? Channels { get; set; }
    public bool IsDefault { get; set; }
}

/// <summary>
/// Subtitle track metadata exposed to the web player UI.
/// </summary>
public sealed class ClipSubtitleStreamDto
{
    public int Index { get; set; }
    public string? Language { get; set; }
    public string DisplayTitle { get; set; } = string.Empty;
    public string? Codec { get; set; }
    public bool IsDefault { get; set; }
    public bool IsForced { get; set; }
    public bool IsExternal { get; set; }
    public bool IsTextSubtitle { get; set; }
    public bool IsImageSubtitle { get; set; }
    public bool CanBurnIn { get; set; }
}

/// <summary>
/// Media source metadata exposed to the web player UI.
/// </summary>
public sealed class ClipMediaSourceDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Container { get; set; }
    public double DurationSeconds { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public bool IsLocalFile { get; set; }
    public List<ClipAudioStreamDto> AudioStreams { get; set; } = [];
    public List<ClipSubtitleStreamDto> SubtitleStreams { get; set; } = [];
}

/// <summary>
/// Response payload for GET /Clipper/Items/{itemId}/Info.
/// </summary>
public sealed class ClipItemInfoResponse
{
    public Guid ItemId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? SeriesName { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public int? ProductionYear { get; set; }
    public double DurationSeconds { get; set; }
    public string? DefaultMediaSourceId { get; set; }
    public List<ClipMediaSourceDto> MediaSources { get; set; } = [];
    public ClipServerLimitsDto Limits { get; set; } = new();
}

/// <summary>
/// Request payload for POST /Clipper/Clips.
/// </summary>
public sealed class CreateClipRequest
{
    public Guid ItemId { get; set; }
    public string? MediaSourceId { get; set; }
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public string Format { get; set; } = "mp4";
    public int Quality { get; set; } = 720;
    public int? AudioStreamIndex { get; set; }
    public int? SubtitleStreamIndex { get; set; }
    public bool CropBlackBars { get; set; }
}

/// <summary>
/// Response payload for POST /Clipper/Clips and GET /Clipper/Clips/{clipId}/Status.
/// </summary>
public sealed class ClipStatusResponse
{
    public Guid ClipId { get; set; }
    public ClipJobStatus Status { get; set; }
    public string Stage { get; set; } = string.Empty;
    public int Progress { get; set; }
    public string? ErrorMessage { get; set; }
    public string Format { get; set; } = "mp4";
    public string ContentType { get; set; } = "video/mp4";
    public long? FileSizeBytes { get; set; }
    public string DownloadFileName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? ExpiresAtUtc { get; set; }
}

/// <summary>
/// Internal resolved subtitle descriptor built strictly from Jellyfin's MediaStream.
/// </summary>
public sealed class ResolvedSubtitleTrack
{
    public int StreamIndex { get; init; }
    public SubtitleKind Kind { get; init; }
    public string? ExternalPath { get; init; }
    public string? Codec { get; init; }
}

/// <summary>
/// Internal validated render plan constructed exclusively from server-side media sources.
/// </summary>
public sealed class ClipRenderRequest
{
    public Guid ClipId { get; init; }
    public Guid OwnerUserId { get; init; }
    public Guid ItemId { get; init; }
    public string SourceVideoPath { get; init; } = string.Empty;
    public int? SourceWidth { get; init; }
    public int? SourceHeight { get; init; }
    public double StartSeconds { get; init; }
    public double EndSeconds { get; init; }
    public double DurationSeconds => EndSeconds - StartSeconds;
    public ClipFormat Format { get; init; }
    public int TargetHeight { get; init; }
    public int? VideoStreamIndex { get; init; }
    public int? AudioStreamIndex { get; init; }
    public bool HasAudio { get; init; }
    public ResolvedSubtitleTrack? Subtitle { get; init; }
    public bool CropBlackBars { get; init; }
    public string OutputFilePath { get; init; } = string.Empty;
    public string TempDirectory { get; init; } = string.Empty;
    public string DownloadFileName { get; init; } = string.Empty;
}

/// <summary>
/// Internal thread-safe state of a single clip job stored in memory and backed by cache disk storage.
/// </summary>
public sealed class ClipJobRecord
{
    private readonly object _sync = new();

    public ClipJobRecord(
        Guid clipId,
        Guid ownerUserId,
        Guid itemId,
        ClipFormat format,
        string filePath,
        string downloadFileName,
        DateTimeOffset createdAtUtc,
        TimeSpan ttl)
    {
        ClipId = clipId;
        OwnerUserId = ownerUserId;
        ItemId = itemId;
        Format = format;
        FilePath = filePath;
        DownloadFileName = downloadFileName;
        ContentType = format == ClipFormat.Gif ? "image/gif" : "video/mp4";
        CreatedAtUtc = createdAtUtc;
        LastAccessedAtUtc = createdAtUtc;
        ExpiresAtUtc = createdAtUtc.Add(ttl);
        Status = ClipJobStatus.Queued;
        Stage = "Queued...";
        CancellationSource = new CancellationTokenSource();
    }

    public Guid ClipId { get; }
    public Guid OwnerUserId { get; }
    public Guid ItemId { get; }
    public ClipFormat Format { get; }
    public string FilePath { get; }
    public string DownloadFileName { get; }
    public string ContentType { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public CancellationTokenSource CancellationSource { get; }

    public ClipJobStatus Status { get; private set; }
    public string Stage { get; private set; }
    public int Progress { get; private set; }
    public string? ErrorMessage { get; private set; }
    public long? FileSizeBytes { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }
    public DateTimeOffset ExpiresAtUtc { get; private set; }
    public DateTimeOffset LastAccessedAtUtc { get; private set; }

    public bool IsActive
    {
        get
        {
            lock (_sync)
            {
                return Status is ClipJobStatus.Queued
                    or ClipJobStatus.Probing
                    or ClipJobStatus.ExtractingSubtitles
                    or ClipJobStatus.Rendering;
            }
        }
    }

    public void UpdateProgress(ClipJobStatus status, string stage, int progress)
    {
        lock (_sync)
        {
            if (Status is ClipJobStatus.Cancelled or ClipJobStatus.Completed or ClipJobStatus.Failed)
            {
                return;
            }

            Status = status;
            Stage = stage;
            Progress = Math.Clamp(progress, 0, 100);
        }
    }

    public void MarkCompleted(long fileSizeBytes, DateTimeOffset completedAtUtc, TimeSpan ttl)
    {
        lock (_sync)
        {
            if (Status == ClipJobStatus.Cancelled)
            {
                return;
            }

            Status = ClipJobStatus.Completed;
            Stage = "Ready";
            Progress = 100;
            FileSizeBytes = fileSizeBytes;
            CompletedAtUtc = completedAtUtc;
            LastAccessedAtUtc = completedAtUtc;
            ExpiresAtUtc = completedAtUtc.Add(ttl);
        }
    }

    public void MarkFailed(string errorMessage, DateTimeOffset failedAtUtc)
    {
        lock (_sync)
        {
            if (Status == ClipJobStatus.Cancelled)
            {
                return;
            }

            Status = ClipJobStatus.Failed;
            Stage = "Failed";
            ErrorMessage = errorMessage;
            CompletedAtUtc = failedAtUtc;
            ExpiresAtUtc = failedAtUtc.AddMinutes(5);
        }
    }

    public void MarkCancelled(DateTimeOffset cancelledAtUtc)
    {
        lock (_sync)
        {
            Status = ClipJobStatus.Cancelled;
            Stage = "Cancelled";
            CompletedAtUtc = cancelledAtUtc;
            ExpiresAtUtc = cancelledAtUtc;
        }
    }

    public void Touch(DateTimeOffset accessedAtUtc)
    {
        lock (_sync)
        {
            LastAccessedAtUtc = accessedAtUtc;
        }
    }

    public ClipStatusResponse ToStatusDto()
    {
        lock (_sync)
        {
            return new ClipStatusResponse
            {
                ClipId = ClipId,
                Status = Status,
                Stage = Stage,
                Progress = Progress,
                ErrorMessage = ErrorMessage,
                Format = Format == ClipFormat.Gif ? "gif" : "mp4",
                ContentType = ContentType,
                FileSizeBytes = FileSizeBytes,
                DownloadFileName = DownloadFileName,
                CreatedAtUtc = CreatedAtUtc,
                ExpiresAtUtc = ExpiresAtUtc
            };
        }
    }
}
