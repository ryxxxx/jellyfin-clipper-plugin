using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Clipper.Configuration;

/// <summary>
/// Configuration for the Jellyfin Clipper plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public const int DefaultMaxMp4DurationSeconds = 60;
    public const int DefaultMaxGifDurationSeconds = 15;
    public const int DefaultMaxConcurrentRenders = 2;
    public const int DefaultFfmpegTimeoutSeconds = 120;
    public const int DefaultCacheTtlMinutes = 30;
    public const int DefaultMaxCacheSizeMb = 1024;

    /// <summary>
    /// Gets or sets the maximum allowed duration in seconds for MP4 clips.
    /// </summary>
    public int MaxMp4DurationSeconds { get; set; } = DefaultMaxMp4DurationSeconds;

    /// <summary>
    /// Gets or sets the maximum allowed duration in seconds for GIF clips.
    /// </summary>
    public int MaxGifDurationSeconds { get; set; } = DefaultMaxGifDurationSeconds;

    /// <summary>
    /// Gets or sets the global maximum number of concurrent FFmpeg render jobs.
    /// </summary>
    public int MaxConcurrentRenders { get; set; } = DefaultMaxConcurrentRenders;

    /// <summary>
    /// Gets or sets the FFmpeg process timeout in seconds.
    /// </summary>
    public int FfmpegTimeoutSeconds { get; set; } = DefaultFfmpegTimeoutSeconds;

    /// <summary>
    /// Gets or sets the time-to-live in minutes for rendered clips in the temporary cache.
    /// </summary>
    public int CacheTtlMinutes { get; set; } = DefaultCacheTtlMinutes;

    /// <summary>
    /// Gets or sets the maximum cache size in megabytes for temporary clips.
    /// </summary>
    public int MaxCacheSizeMb { get; set; } = DefaultMaxCacheSizeMb;

    /// <summary>
    /// Gets or sets a value indicating whether the optional black-bar auto-crop toggle is enabled.
    /// </summary>
    public bool EnableAutoCrop { get; set; } = true;

    /// <summary>
    /// Gets the server-clamped maximum MP4 clip duration in seconds (5..300).
    /// </summary>
    public int EffectiveMaxMp4DurationSeconds => Math.Clamp(MaxMp4DurationSeconds, 5, 300);

    /// <summary>
    /// Gets the server-clamped maximum GIF clip duration in seconds (2..60).
    /// </summary>
    public int EffectiveMaxGifDurationSeconds => Math.Clamp(MaxGifDurationSeconds, 2, 60);

    /// <summary>
    /// Gets the server-clamped maximum concurrent renders (1..8).
    /// </summary>
    public int EffectiveMaxConcurrentRenders => Math.Clamp(MaxConcurrentRenders, 1, 8);

    /// <summary>
    /// Gets the server-clamped FFmpeg timeout in seconds (30..600).
    /// </summary>
    public int EffectiveFfmpegTimeoutSeconds => Math.Clamp(FfmpegTimeoutSeconds, 30, 600);

    /// <summary>
    /// Gets the server-clamped cache TTL in minutes (5..1440).
    /// </summary>
    public int EffectiveCacheTtlMinutes => Math.Clamp(CacheTtlMinutes, 5, 1440);

    /// <summary>
    /// Gets the server-clamped maximum cache size in bytes (64 MB..16 GB).
    /// </summary>
    public long EffectiveMaxCacheSizeBytes => (long)Math.Clamp(MaxCacheSizeMb, 64, 16384) * 1024L * 1024L;
}
