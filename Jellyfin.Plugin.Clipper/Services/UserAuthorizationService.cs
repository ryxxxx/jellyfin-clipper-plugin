using System.Security.Claims;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Clipper.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.Clipper.Services;

public sealed record AuthorizedMediaResult(
    User User,
    Video Video,
    IReadOnlyList<MediaSourceInfo> MediaSources);

public interface IUserAuthorizationService
{
    User? ResolveAuthenticatedUser(ClaimsPrincipal? principal);

    AuthorizedMediaResult? ResolveAuthorizedVideo(ClaimsPrincipal? principal, Guid itemId, out int errorStatusCode, out string? errorMessage);

    MediaSourceInfo? ResolveMediaSource(AuthorizedMediaResult authorizedMedia, string? mediaSourceId, out string? errorMessage);

    ResolvedSubtitleTrack? ResolveSubtitleTrack(MediaSourceInfo mediaSource, int? subtitleStreamIndex, out string? errorMessage);

    int? ResolveAudioStreamIndex(MediaSourceInfo mediaSource, int? requestedAudioStreamIndex, out bool hasAudio, out string? errorMessage);
}

/// <summary>
/// Strictly derives authenticated user identity from Jellyfin claims and enforces item/library/stream authorization.
/// </summary>
public sealed class UserAuthorizationService : IUserAuthorizationService
{
    /// <summary>
    /// Jellyfin's internal claim key populated by CustomAuthenticationHandler.
    /// </summary>
    public const string JellyfinUserIdClaimType = "Jellyfin-UserId";
    public const string JellyfinIsApiKeyClaimType = "Jellyfin-IsApiKey";

    private static readonly HashSet<string> ImageSubtitleCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "pgssub", "hdmv_pgs_subtitle", "pgs",
        "dvdsub", "dvd_subtitle", "vobsub",
        "dvbsub", "dvb_subtitle",
        "xsub"
    };

    private static readonly HashSet<string> TextSubtitleCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "subrip", "srt",
        "ass", "ssa",
        "webvtt", "vtt",
        "mov_text", "tx3g",
        "text", "utf8", "smi", "sami", "microdvd", "subviewer", "ttml", "eia_608", "eia_708"
    };

    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;

    public UserAuthorizationService(
        IUserManager userManager,
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager)
    {
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
        _mediaSourceManager = mediaSourceManager ?? throw new ArgumentNullException(nameof(mediaSourceManager));
    }

    public User? ResolveAuthenticatedUser(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is not { IsAuthenticated: true })
        {
            return null;
        }

        // Reject raw server-wide API keys that are not bound to an authenticated Jellyfin user.
        var isApiKeyClaim = principal.FindFirst(JellyfinIsApiKeyClaimType)?.Value;
        var userIdClaim = principal.FindFirst(JellyfinUserIdClaimType)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (!string.IsNullOrWhiteSpace(userIdClaim) &&
            Guid.TryParse(userIdClaim, out var userId) &&
            userId != Guid.Empty)
        {
            return _userManager.GetUserById(userId);
        }

        if (string.Equals(isApiKeyClaim, "true", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var username = principal.FindFirst(ClaimTypes.Name)?.Value;
        if (!string.IsNullOrWhiteSpace(username))
        {
            return _userManager.GetUserByName(username);
        }

        return null;
    }

    public AuthorizedMediaResult? ResolveAuthorizedVideo(
        ClaimsPrincipal? principal,
        Guid itemId,
        out int errorStatusCode,
        out string? errorMessage)
    {
        var user = ResolveAuthenticatedUser(principal);
        if (user is null)
        {
            errorStatusCode = 401;
            errorMessage = "Authentication required.";
            return null;
        }

        if (itemId == Guid.Empty)
        {
            errorStatusCode = 400;
            errorMessage = "A valid itemId is required.";
            return null;
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            errorStatusCode = 404;
            errorMessage = "Media item not found.";
            return null;
        }

        // Enforce both parental/tag visibility and library/parent-folder access permissions.
        if (!item.IsVisible(user) || !item.IsVisibleStandalone(user))
        {
            errorStatusCode = 403;
            errorMessage = "You do not have permission to access this media item.";
            return null;
        }

        if (item is not Video video)
        {
            errorStatusCode = 400;
            errorMessage = "Only video items can be clipped.";
            return null;
        }

        var mediaSources = _mediaSourceManager.GetStaticMediaSources(video, false, user);
        if (mediaSources is null || mediaSources.Count == 0)
        {
            errorStatusCode = 404;
            errorMessage = "No playable media sources found for this item.";
            return null;
        }

        errorStatusCode = 200;
        errorMessage = null;
        return new AuthorizedMediaResult(user, video, mediaSources);
    }

    public MediaSourceInfo? ResolveMediaSource(
        AuthorizedMediaResult authorizedMedia,
        string? mediaSourceId,
        out string? errorMessage)
    {
        MediaSourceInfo? selected;
        if (string.IsNullOrWhiteSpace(mediaSourceId))
        {
            selected = authorizedMedia.MediaSources.FirstOrDefault(ms => ms.Protocol == MediaProtocol.File)
                ?? authorizedMedia.MediaSources.FirstOrDefault();
        }
        else
        {
            selected = authorizedMedia.MediaSources.FirstOrDefault(ms =>
                string.Equals(ms.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase));
        }

        if (selected is null)
        {
            errorMessage = "The requested media source does not belong to this item.";
            return null;
        }

        if (selected.Protocol != MediaProtocol.File || string.IsNullOrWhiteSpace(selected.Path))
        {
            errorMessage = "Only local file-backed media sources can be clipped.";
            return null;
        }

        if (!File.Exists(selected.Path))
        {
            errorMessage = "Source media file is not accessible on disk.";
            return null;
        }

        errorMessage = null;
        return selected;
    }

    public ResolvedSubtitleTrack? ResolveSubtitleTrack(
        MediaSourceInfo mediaSource,
        int? subtitleStreamIndex,
        out string? errorMessage)
    {
        errorMessage = null;

        if (!subtitleStreamIndex.HasValue || subtitleStreamIndex.Value < 0)
        {
            return null;
        }

        var stream = mediaSource.MediaStreams?
            .FirstOrDefault(s => s.Type == MediaStreamType.Subtitle && s.Index == subtitleStreamIndex.Value);

        if (stream is null)
        {
            errorMessage = "The requested subtitle stream does not exist on this media source.";
            return null;
        }

        var kind = ClassifySubtitle(stream);
        if (kind == SubtitleKind.None)
        {
            errorMessage = $"Subtitle codec '{stream.Codec ?? "unknown"}' cannot be burned into clips.";
            return null;
        }

        if (kind == SubtitleKind.TextExternal)
        {
            if (string.IsNullOrWhiteSpace(stream.Path) || !File.Exists(stream.Path))
            {
                errorMessage = "External subtitle file is not accessible on disk.";
                return null;
            }
        }

        return new ResolvedSubtitleTrack
        {
            StreamIndex = stream.Index,
            Kind = kind,
            ExternalPath = stream.IsExternal ? stream.Path : null,
            Codec = stream.Codec
        };
    }

    public int? ResolveAudioStreamIndex(
        MediaSourceInfo mediaSource,
        int? requestedAudioStreamIndex,
        out bool hasAudio,
        out string? errorMessage)
    {
        errorMessage = null;
        var audioStreams = mediaSource.MediaStreams?
            .Where(s => s.Type == MediaStreamType.Audio)
            .ToList() ?? [];

        if (audioStreams.Count == 0)
        {
            hasAudio = false;
            return null;
        }

        hasAudio = true;

        if (!requestedAudioStreamIndex.HasValue || requestedAudioStreamIndex.Value < 0)
        {
            var defaultAudio = audioStreams.FirstOrDefault(s => s.IsDefault) ?? audioStreams[0];
            return defaultAudio.Index;
        }

        var match = audioStreams.FirstOrDefault(s => s.Index == requestedAudioStreamIndex.Value);
        if (match is null)
        {
            errorMessage = "The requested audio stream does not exist on this media source.";
            return null;
        }

        return match.Index;
    }

    public static SubtitleKind ClassifySubtitle(MediaStream stream)
    {
        if (stream.Type != MediaStreamType.Subtitle)
        {
            return SubtitleKind.None;
        }

        var codec = stream.Codec?.Trim() ?? string.Empty;

        if (stream.IsTextSubtitleStream || TextSubtitleCodecs.Contains(codec))
        {
            return stream.IsExternal ? SubtitleKind.TextExternal : SubtitleKind.TextEmbedded;
        }

        if (!stream.IsExternal && ImageSubtitleCodecs.Contains(codec))
        {
            return SubtitleKind.ImageEmbedded;
        }

        return SubtitleKind.None;
    }
}
