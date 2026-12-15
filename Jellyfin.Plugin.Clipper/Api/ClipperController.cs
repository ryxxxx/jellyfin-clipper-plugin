using System.Globalization;
using System.Reflection;
using Jellyfin.Plugin.Clipper.Configuration;
using Jellyfin.Plugin.Clipper.Models;
using Jellyfin.Plugin.Clipper.Services;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Api;

/// <summary>
/// Native Jellyfin REST API controller for clipping MP4s and GIFs.
/// Every clip API endpoint requires Jellyfin-native [Authorize]; only static JS/CSS assets are [AllowAnonymous].
/// </summary>
[ApiController]
[Authorize]
[Route("Clipper")]
public sealed class ClipperController : ControllerBase
{
    private const double MinClipDurationSeconds = 0.5;
    private static readonly int[] AllowedMp4Heights = [480, 720, 1080];
    private static readonly int[] AllowedGifHeights = [480, 720];

    private readonly IUserAuthorizationService _authService;
    private readonly IClipStore _clipStore;
    private readonly IClipRenderService _renderService;
    private readonly Func<PluginConfiguration> _configProvider;
    private readonly ILogger<ClipperController> _logger;

    public ClipperController(
        IUserAuthorizationService authService,
        IClipStore clipStore,
        IClipRenderService renderService,
        ILogger<ClipperController> logger)
        : this(
            authService,
            clipStore,
            renderService,
            () => Plugin.Instance?.Configuration ?? new PluginConfiguration(),
            logger)
    {
    }

    internal ClipperController(
        IUserAuthorizationService authService,
        IClipStore clipStore,
        IClipRenderService renderService,
        Func<PluginConfiguration> configProvider,
        ILogger<ClipperController> logger)
    {
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _clipStore = clipStore ?? throw new ArgumentNullException(nameof(clipStore));
        _renderService = renderService ?? throw new ArgumentNullException(nameof(renderService));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Serves the embedded frontend JavaScript bundle.
    /// </summary>
    [HttpGet("assets/clipper.js")]
    [HttpHead("assets/clipper.js")]
    [AllowAnonymous]
    [Produces("application/javascript")]
    public IActionResult GetScript([FromQuery] string? v)
    {
        return ServeEmbeddedAsset("Jellyfin.Plugin.Clipper.Web.clipper.js", "application/javascript; charset=utf-8", v);
    }

    /// <summary>
    /// Serves the embedded frontend stylesheet.
    /// </summary>
    [HttpGet("assets/clipper.css")]
    [HttpHead("assets/clipper.css")]
    [AllowAnonymous]
    [Produces("text/css")]
    public IActionResult GetStyles([FromQuery] string? v)
    {
        return ServeEmbeddedAsset("Jellyfin.Plugin.Clipper.Web.clipper.css", "text/css; charset=utf-8", v);
    }

    /// <summary>
    /// Returns clip metadata, available audio/subtitle tracks, and server limits for an authorized media item.
    /// </summary>
    [HttpGet("Items/{itemId:guid}/Info")]
    [Authorize]
    [ProducesResponseType(typeof(ClipItemInfoResponse), StatusCodes.Status200OK)]
    public ActionResult<ClipItemInfoResponse> GetItemInfo([FromRoute] Guid itemId)
    {
        var authorized = _authService.ResolveAuthorizedVideo(User, itemId, out var statusCode, out var error);
        if (authorized is null)
        {
            return StatusCode(statusCode, new { error });
        }

        var config = _configProvider();
        var video = authorized.Video;
        var episode = video as Episode;

        var sourcesDto = authorized.MediaSources.Select(MapMediaSource).ToList();
        var defaultSource = sourcesDto.FirstOrDefault(s => s.IsLocalFile) ?? sourcesDto.FirstOrDefault();

        var durationSeconds = defaultSource?.DurationSeconds ?? 0;
        if (durationSeconds <= 0 && video.RunTimeTicks.HasValue && video.RunTimeTicks.Value > 0)
        {
            durationSeconds = TimeSpan.FromTicks(video.RunTimeTicks.Value).TotalSeconds;
        }

        Response.Headers.CacheControl = "private, no-store";

        return Ok(new ClipItemInfoResponse
        {
            ItemId = video.Id,
            Title = video.Name ?? "Video",
            SeriesName = episode?.SeriesName,
            SeasonNumber = episode?.ParentIndexNumber,
            EpisodeNumber = episode?.IndexNumber,
            ProductionYear = video.ProductionYear,
            DurationSeconds = durationSeconds,
            DefaultMediaSourceId = defaultSource?.Id,
            MediaSources = sourcesDto,
            Limits = new ClipServerLimitsDto
            {
                MaxMp4DurationSeconds = config.EffectiveMaxMp4DurationSeconds,
                MaxGifDurationSeconds = config.EffectiveMaxGifDurationSeconds,
                MinDurationSeconds = MinClipDurationSeconds,
                EnableAutoCrop = config.EnableAutoCrop,
                AllowedMp4Heights = AllowedMp4Heights,
                AllowedGifHeights = AllowedGifHeights
            }
        });
    }

    /// <summary>
    /// Validates and enqueues a new MP4 or GIF clip render job owned by the authenticated user.
    /// </summary>
    [HttpPost("Clips")]
    [Authorize]
    [ProducesResponseType(typeof(ClipStatusResponse), StatusCodes.Status202Accepted)]
    public ActionResult<ClipStatusResponse> CreateClip([FromBody] CreateClipRequest? request)
    {
        if (request is null)
        {
            return BadRequest(new { error = "Request body is required." });
        }

        var authorized = _authService.ResolveAuthorizedVideo(User, request.ItemId, out var statusCode, out var authError);
        if (authorized is null)
        {
            return StatusCode(statusCode, new { error = authError });
        }

        if (!TryParseFormat(request.Format, out var format))
        {
            return BadRequest(new { error = "Unsupported clip format. Allowed formats are 'mp4' and 'gif'." });
        }

        var allowedHeights = format == ClipFormat.Gif ? AllowedGifHeights : AllowedMp4Heights;
        if (!allowedHeights.Contains(request.Quality))
        {
            var list = string.Join(", ", allowedHeights.Select(h => $"{h}p"));
            return BadRequest(new { error = $"Unsupported quality '{request.Quality}p' for {format.ToString().ToUpperInvariant()}. Allowed: {list}." });
        }

        if (double.IsNaN(request.StartSeconds) || double.IsInfinity(request.StartSeconds) ||
            double.IsNaN(request.EndSeconds) || double.IsInfinity(request.EndSeconds))
        {
            return BadRequest(new { error = "Start and end timestamps must be valid finite numbers." });
        }

        if (request.StartSeconds < 0)
        {
            return BadRequest(new { error = "Start time cannot be negative." });
        }

        var mediaSource = _authService.ResolveMediaSource(authorized, request.MediaSourceId, out var mediaSourceError);
        if (mediaSource is null)
        {
            return BadRequest(new { error = mediaSourceError });
        }

        var startSeconds = request.StartSeconds;
        var endSeconds = request.EndSeconds;

        var mediaDurationTicks = mediaSource.RunTimeTicks ?? authorized.Video.RunTimeTicks;
        if (mediaDurationTicks.HasValue && mediaDurationTicks.Value > 0)
        {
            var mediaDurationSeconds = TimeSpan.FromTicks(mediaDurationTicks.Value).TotalSeconds;
            if (startSeconds >= mediaDurationSeconds)
            {
                return BadRequest(new { error = "Start time exceeds the media duration." });
            }

            if (endSeconds > mediaDurationSeconds)
            {
                endSeconds = mediaDurationSeconds;
            }
        }

        var durationSeconds = endSeconds - startSeconds;
        if (durationSeconds < MinClipDurationSeconds)
        {
            return BadRequest(new { error = $"Clip duration must be at least {MinClipDurationSeconds.ToString("0.0", CultureInfo.InvariantCulture)} seconds." });
        }

        var config = _configProvider();
        var maxDuration = format == ClipFormat.Gif
            ? config.EffectiveMaxGifDurationSeconds
            : config.EffectiveMaxMp4DurationSeconds;

        if (durationSeconds > maxDuration + 1e-6)
        {
            return BadRequest(new { error = $"Clip duration ({durationSeconds:0.1}s) exceeds the {maxDuration}s limit for {format.ToString().ToUpperInvariant()}." });
        }

        var audioStreamIndex = _authService.ResolveAudioStreamIndex(
            mediaSource,
            request.AudioStreamIndex,
            out var hasAudio,
            out var audioError);

        if (audioError is not null)
        {
            return BadRequest(new { error = audioError });
        }

        var subtitleTrack = _authService.ResolveSubtitleTrack(
            mediaSource,
            request.SubtitleStreamIndex,
            out var subtitleError);

        if (subtitleError is not null)
        {
            return BadRequest(new { error = subtitleError });
        }

        var episode = authorized.Video as Episode;
        var downloadFileName = ClipFfmpegCommandBuilder.BuildDownloadFileName(
            authorized.Video.Name ?? "Clip",
            episode?.SeriesName,
            episode?.ParentIndexNumber,
            episode?.IndexNumber,
            startSeconds,
            format);

        if (!_clipStore.TryRegisterJob(
                authorized.User.Id,
                authorized.Video.Id,
                format,
                downloadFileName,
                out var job,
                out var slotError) || job is null)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = slotError });
        }

        var primaryVideoStream = mediaSource.MediaStreams?
            .FirstOrDefault(s => s.Type == MediaStreamType.Video);

        var renderRequest = new ClipRenderRequest
        {
            ClipId = job.ClipId,
            OwnerUserId = authorized.User.Id,
            ItemId = authorized.Video.Id,
            SourceVideoPath = mediaSource.Path!,
            SourceWidth = primaryVideoStream?.Width,
            SourceHeight = primaryVideoStream?.Height,
            StartSeconds = startSeconds,
            EndSeconds = endSeconds,
            Format = format,
            TargetHeight = request.Quality,
            VideoStreamIndex = primaryVideoStream?.Index,
            AudioStreamIndex = audioStreamIndex,
            HasAudio = hasAudio,
            Subtitle = subtitleTrack,
            CropBlackBars = request.CropBlackBars && config.EnableAutoCrop,
            OutputFilePath = job.FilePath,
            TempDirectory = _clipStore.CacheDirectory,
            DownloadFileName = downloadFileName
        };

        _renderService.EnqueueRender(job, renderRequest);

        _logger.LogDebug(
            "Queued clip {ClipId} ({Format} {Height}p, {Start:0.2}s-{End:0.2}s) for user {UserId} on item {ItemId}.",
            job.ClipId,
            format,
            request.Quality,
            startSeconds,
            endSeconds,
            authorized.User.Id,
            authorized.Video.Id);

        Response.Headers.CacheControl = "private, no-store";
        return Accepted(job.ToStatusDto());
    }

    /// <summary>
    /// Polls the render status and stage progress of a clip owned by the authenticated user.
    /// </summary>
    [HttpGet("Clips/{clipId:guid}/Status")]
    [Authorize]
    [ProducesResponseType(typeof(ClipStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<ClipStatusResponse> GetClipStatus([FromRoute] Guid clipId)
    {
        var user = _authService.ResolveAuthenticatedUser(User);
        if (user is null)
        {
            return Unauthorized(new { error = "Authentication required." });
        }

        var access = _clipStore.GetForUser(clipId, user.Id);
        return access.Status switch
        {
            ClipAccessStatus.Forbidden => StatusCode(StatusCodes.Status403Forbidden, new { error = "You do not own this clip." }),
            ClipAccessStatus.NotFound => NotFound(new { error = "Clip not found or expired." }),
            _ => OkWithNoStore(access.Job!.ToStatusDto())
        };
    }

    /// <summary>
    /// Downloads a completed clip owned by the authenticated user.
    /// Strictly requires Jellyfin authentication; no public/anonymous share URLs exist.
    /// </summary>
    [HttpGet("Clips/{clipId:guid}/Download")]
    [Authorize]
    public IActionResult DownloadClip([FromRoute] Guid clipId)
    {
        var user = _authService.ResolveAuthenticatedUser(User);
        if (user is null)
        {
            return Unauthorized(new { error = "Authentication required." });
        }

        var access = _clipStore.GetForUser(clipId, user.Id);
        if (access.Status == ClipAccessStatus.Forbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "You do not own this clip." });
        }

        if (access.Status == ClipAccessStatus.NotFound || access.Job is null)
        {
            return NotFound(new { error = "Clip not found or expired." });
        }

        var job = access.Job;
        if (job.Status != ClipJobStatus.Completed)
        {
            return Conflict(new { error = $"Clip is not ready for download (current status: {job.Status})." });
        }

        if (!System.IO.File.Exists(job.FilePath))
        {
            return NotFound(new { error = "Rendered clip file is no longer available." });
        }

        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";

        return PhysicalFile(job.FilePath, job.ContentType, job.DownloadFileName, enableRangeProcessing: true);
    }

    /// <summary>
    /// Cancels an active render or deletes a completed clip owned by the authenticated user.
    /// </summary>
    [HttpDelete("Clips/{clipId:guid}")]
    [Authorize]
    public IActionResult DeleteClip([FromRoute] Guid clipId)
    {
        var user = _authService.ResolveAuthenticatedUser(User);
        if (user is null)
        {
            return Unauthorized(new { error = "Authentication required." });
        }

        var access = _clipStore.DeleteOrCancelForUser(clipId, user.Id);
        return access.Status switch
        {
            ClipAccessStatus.Forbidden => StatusCode(StatusCodes.Status403Forbidden, new { error = "You do not own this clip." }),
            ClipAccessStatus.NotFound => NotFound(new { error = "Clip not found or already deleted." }),
            _ => NoContent()
        };
    }

    private ActionResult<ClipStatusResponse> OkWithNoStore(ClipStatusResponse dto)
    {
        Response.Headers.CacheControl = "private, no-store";
        return Ok(dto);
    }

    private IActionResult ServeEmbeddedAsset(string resourceName, string contentType, string? versionQuery)
    {
        var assembly = typeof(Plugin).Assembly;
        var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = string.IsNullOrWhiteSpace(versionQuery)
            ? "no-cache"
            : "public, max-age=31536000, immutable";

        return File(stream, contentType);
    }

    private static bool TryParseFormat(string? rawFormat, out ClipFormat format)
    {
        if (string.Equals(rawFormat, "mp4", StringComparison.OrdinalIgnoreCase))
        {
            format = ClipFormat.Mp4;
            return true;
        }

        if (string.Equals(rawFormat, "gif", StringComparison.OrdinalIgnoreCase))
        {
            format = ClipFormat.Gif;
            return true;
        }

        format = default;
        return false;
    }

    private static ClipMediaSourceDto MapMediaSource(MediaSourceInfo ms)
    {
        var streams = ms.MediaStreams ?? [];
        var videoStream = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);

        var audioStreams = streams
            .Where(s => s.Type == MediaStreamType.Audio)
            .Select(s => new ClipAudioStreamDto
            {
                Index = s.Index,
                Language = s.Language,
                DisplayTitle = BuildTrackDisplayTitle(s, "Audio"),
                Codec = s.Codec,
                Channels = s.Channels,
                IsDefault = s.IsDefault
            })
            .ToList();

        var subtitleStreams = streams
            .Where(s => s.Type == MediaStreamType.Subtitle)
            .Select(s =>
            {
                var kind = UserAuthorizationService.ClassifySubtitle(s);
                return new ClipSubtitleStreamDto
                {
                    Index = s.Index,
                    Language = s.Language,
                    DisplayTitle = BuildTrackDisplayTitle(s, "Subtitle"),
                    Codec = s.Codec,
                    IsDefault = s.IsDefault,
                    IsForced = s.IsForced,
                    IsExternal = s.IsExternal,
                    IsTextSubtitle = kind is SubtitleKind.TextEmbedded or SubtitleKind.TextExternal,
                    IsImageSubtitle = kind == SubtitleKind.ImageEmbedded,
                    CanBurnIn = kind != SubtitleKind.None
                };
            })
            .ToList();

        var durationSeconds = ms.RunTimeTicks.HasValue && ms.RunTimeTicks.Value > 0
            ? TimeSpan.FromTicks(ms.RunTimeTicks.Value).TotalSeconds
            : 0;

        return new ClipMediaSourceDto
        {
            Id = ms.Id ?? string.Empty,
            Name = ms.Name ?? ms.Container ?? "Default",
            Container = ms.Container,
            DurationSeconds = durationSeconds,
            Width = videoStream?.Width,
            Height = videoStream?.Height,
            IsLocalFile = ms.Protocol == MediaProtocol.File && !string.IsNullOrWhiteSpace(ms.Path),
            AudioStreams = audioStreams,
            SubtitleStreams = subtitleStreams
        };
    }

    private static string BuildTrackDisplayTitle(MediaStream stream, string fallbackPrefix)
    {
        if (!string.IsNullOrWhiteSpace(stream.DisplayTitle))
        {
            return stream.DisplayTitle;
        }

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(stream.Title))
        {
            parts.Add(stream.Title);
        }

        if (!string.IsNullOrWhiteSpace(stream.Language))
        {
            parts.Add(stream.Language.ToUpperInvariant());
        }

        if (!string.IsNullOrWhiteSpace(stream.Codec))
        {
            parts.Add(stream.Codec.ToUpperInvariant());
        }

        if (stream.IsForced)
        {
            parts.Add("Forced");
        }

        if (stream.IsExternal)
        {
            parts.Add("External");
        }

        return parts.Count > 0
            ? string.Join(" · ", parts)
            : FormattableString.Invariant($"{fallbackPrefix} #{stream.Index}");
    }
}
