using Jellyfin.Plugin.Clipper.Configuration;
using Jellyfin.Plugin.Clipper.Models;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Services;

public enum ClipAccessStatus
{
    Allowed,
    NotFound,
    Forbidden
}

public readonly record struct ClipAccessResult(ClipAccessStatus Status, ClipJobRecord? Job);

public interface IClipStore
{
    string CacheDirectory { get; }

    bool TryRegisterJob(
        Guid ownerUserId,
        Guid itemId,
        ClipFormat format,
        string downloadFileName,
        out ClipJobRecord? job,
        out string? errorMessage);

    ClipAccessResult GetForUser(Guid clipId, Guid userId);

    ClipAccessResult DeleteOrCancelForUser(Guid clipId, Guid userId);

    string GetSafeTempFilePath(Guid clipId, string suffix);

    void CleanupJobTempFiles(Guid clipId);

    int CleanupExpiredAndEnforceQuota(bool removeOrphanedFiles = false);

    void CancelAllActive();
}

/// <summary>
/// Manages temporary clip files, per-user active job limits, ownership checks, TTL expiration, and cache quota eviction.
/// </summary>
public sealed class ClipStore : IClipStore
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, ClipJobRecord> _jobs = new();
    private readonly ILogger<ClipStore> _logger;
    private readonly Func<PluginConfiguration> _configProvider;
    private readonly TimeProvider _timeProvider;
    private readonly string _normalizedCacheDirWithSeparator;

    public ClipStore(
        IApplicationPaths applicationPaths,
        ILogger<ClipStore> logger)
        : this(
            Path.Combine(applicationPaths.CachePath, "clipper"),
            () => Plugin.Instance?.Configuration ?? new PluginConfiguration(),
            TimeProvider.System,
            logger)
    {
    }

    public ClipStore(
        string cacheDirectory,
        Func<PluginConfiguration> configProvider,
        TimeProvider timeProvider,
        ILogger<ClipStore> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        CacheDirectory = Path.GetFullPath(cacheDirectory);
        Directory.CreateDirectory(CacheDirectory);
        _normalizedCacheDirWithSeparator = CacheDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? CacheDirectory
            : CacheDirectory + Path.DirectorySeparatorChar;
    }

    public string CacheDirectory { get; }

    public bool TryRegisterJob(
        Guid ownerUserId,
        Guid itemId,
        ClipFormat format,
        string downloadFileName,
        out ClipJobRecord? job,
        out string? errorMessage)
    {
        if (ownerUserId == Guid.Empty)
        {
            job = null;
            errorMessage = "Invalid user identity.";
            return false;
        }

        var config = _configProvider();
        var now = _timeProvider.GetUtcNow();
        var ttl = TimeSpan.FromMinutes(config.EffectiveCacheTtlMinutes);

        lock (_sync)
        {
            CleanupExpiredLocked(now);

            var hasActiveJob = _jobs.Values.Any(existing =>
                existing.OwnerUserId == ownerUserId && existing.IsActive);

            if (hasActiveJob)
            {
                job = null;
                errorMessage = "You already have a clip rendering in progress. Wait for it to finish or cancel it before starting another.";
                return false;
            }

            var clipId = Guid.NewGuid();
            var extension = format == ClipFormat.Gif ? ".gif" : ".mp4";
            var outputFilePath = ResolveSafePath($"{clipId:N}{extension}");

            job = new ClipJobRecord(
                clipId,
                ownerUserId,
                itemId,
                format,
                outputFilePath,
                downloadFileName,
                now,
                ttl);

            _jobs[clipId] = job;
            errorMessage = null;
            return true;
        }
    }

    public ClipAccessResult GetForUser(Guid clipId, Guid userId)
    {
        if (clipId == Guid.Empty || userId == Guid.Empty)
        {
            return new ClipAccessResult(ClipAccessStatus.NotFound, null);
        }

        var now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (!_jobs.TryGetValue(clipId, out var job))
            {
                return new ClipAccessResult(ClipAccessStatus.NotFound, null);
            }

            // Strict ownership check BEFORE any expiry/state disclosure.
            if (job.OwnerUserId != userId)
            {
                return new ClipAccessResult(ClipAccessStatus.Forbidden, null);
            }

            if (!job.IsActive && now >= job.ExpiresAtUtc)
            {
                RemoveJobLocked(job);
                return new ClipAccessResult(ClipAccessStatus.NotFound, null);
            }

            job.Touch(now);
            return new ClipAccessResult(ClipAccessStatus.Allowed, job);
        }
    }

    public ClipAccessResult DeleteOrCancelForUser(Guid clipId, Guid userId)
    {
        if (clipId == Guid.Empty || userId == Guid.Empty)
        {
            return new ClipAccessResult(ClipAccessStatus.NotFound, null);
        }

        var now = _timeProvider.GetUtcNow();
        ClipJobRecord? jobToCancel = null;

        lock (_sync)
        {
            if (!_jobs.TryGetValue(clipId, out var job))
            {
                return new ClipAccessResult(ClipAccessStatus.NotFound, null);
            }

            if (job.OwnerUserId != userId)
            {
                return new ClipAccessResult(ClipAccessStatus.Forbidden, null);
            }

            jobToCancel = job;
            job.MarkCancelled(now);
            _jobs.Remove(clipId);
        }

        try
        {
            jobToCancel.CancellationSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore already-disposed CTS.
        }

        TryDeleteFile(jobToCancel.FilePath);
        CleanupJobTempFiles(clipId);

        return new ClipAccessResult(ClipAccessStatus.Allowed, jobToCancel);
    }

    public string GetSafeTempFilePath(Guid clipId, string suffix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(suffix);

        if (suffix.Contains('/') || suffix.Contains('\\') || suffix.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid temporary file suffix.", nameof(suffix));
        }

        return ResolveSafePath($"{clipId:N}_{suffix}");
    }

    public void CleanupJobTempFiles(Guid clipId)
    {
        if (!Directory.Exists(CacheDirectory))
        {
            return;
        }

        var prefix = $"{clipId:N}_";
        try
        {
            foreach (var file in Directory.EnumerateFiles(CacheDirectory, $"{prefix}*"))
            {
                TryDeleteFile(file);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to enumerate temp files for clip {ClipId}", clipId);
        }
    }

    public int CleanupExpiredAndEnforceQuota(bool removeOrphanedFiles = false)
    {
        var config = _configProvider();
        var maxBytes = config.EffectiveMaxCacheSizeBytes;
        var now = _timeProvider.GetUtcNow();
        var removedCount = 0;

        lock (_sync)
        {
            removedCount += CleanupExpiredLocked(now);
            removedCount += EnforceQuotaLocked(maxBytes);

            if (removeOrphanedFiles)
            {
                removedCount += RemoveOrphanedFilesLocked(now);
            }
        }

        return removedCount;
    }

    public void CancelAllActive()
    {
        List<ClipJobRecord> activeJobs;
        var now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            activeJobs = _jobs.Values.Where(j => j.IsActive).ToList();
            foreach (var job in activeJobs)
            {
                job.MarkCancelled(now);
            }
        }

        foreach (var job in activeJobs)
        {
            try
            {
                job.CancellationSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore.
            }
        }
    }

    private int CleanupExpiredLocked(DateTimeOffset now)
    {
        var expired = _jobs.Values
            .Where(job => !job.IsActive && now >= job.ExpiresAtUtc)
            .ToList();

        foreach (var job in expired)
        {
            RemoveJobLocked(job);
        }

        return expired.Count;
    }

    private int EnforceQuotaLocked(long maxBytes)
    {
        var completed = _jobs.Values
            .Where(job => job.Status == ClipJobStatus.Completed)
            .Select(job => new { Job = job, Size = GetActualFileSize(job) })
            .OrderBy(entry => entry.Job.LastAccessedAtUtc)
            .ThenBy(entry => entry.Job.CompletedAtUtc ?? entry.Job.CreatedAtUtc)
            .ToList();

        var totalBytes = completed.Sum(entry => entry.Size);
        if (totalBytes <= maxBytes)
        {
            return 0;
        }

        var evicted = 0;
        foreach (var entry in completed)
        {
            if (totalBytes <= maxBytes)
            {
                break;
            }

            RemoveJobLocked(entry.Job);
            totalBytes -= entry.Size;
            evicted++;
        }

        if (evicted > 0)
        {
            _logger.LogInformation(
                "Evicted {Count} cached clip(s) to satisfy {MaxMb} MB cache quota.",
                evicted,
                maxBytes / (1024 * 1024));
        }

        return evicted;
    }

    private int RemoveOrphanedFilesLocked(DateTimeOffset now)
    {
        if (!Directory.Exists(CacheDirectory))
        {
            return 0;
        }

        var activePrefixes = _jobs.Keys
            .Select(id => id.ToString("N"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(CacheDirectory))
            {
                var fileName = Path.GetFileName(file);
                var dotOrUnderscore = fileName.IndexOfAny(['.', '_']);
                var idPart = dotOrUnderscore > 0 ? fileName[..dotOrUnderscore] : fileName;

                if (activePrefixes.Contains(idPart))
                {
                    continue;
                }

                // Avoid racing with files written within the last 2 minutes unless it's a startup sweep
                var lastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                if (now - lastWriteUtc < TimeSpan.FromMinutes(2) && _jobs.Count > 0)
                {
                    continue;
                }

                if (TryDeleteFile(file))
                {
                    removed++;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during orphaned clipper cache cleanup.");
        }

        return removed;
    }

    private void RemoveJobLocked(ClipJobRecord job)
    {
        _jobs.Remove(job.ClipId);
        TryDeleteFile(job.FilePath);
        CleanupJobTempFiles(job.ClipId);
        try
        {
            job.CancellationSource.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Ignore.
        }
    }

    private static long GetActualFileSize(ClipJobRecord job)
    {
        try
        {
            if (File.Exists(job.FilePath))
            {
                return new FileInfo(job.FilePath).Length;
            }
        }
        catch
        {
            // Fall back to tracked size.
        }

        return job.FileSizeBytes ?? 0;
    }

    private string ResolveSafePath(string fileName)
    {
        Directory.CreateDirectory(CacheDirectory);
        var fullPath = Path.GetFullPath(Path.Combine(CacheDirectory, fileName));
        if (!fullPath.StartsWith(_normalizedCacheDirWithSeparator, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Resolved clip cache path escapes the clipper cache directory.");
        }

        return fullPath;
    }

    private bool TryDeleteFile(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!fullPath.StartsWith(_normalizedCacheDirWithSeparator, StringComparison.Ordinal))
            {
                return false;
            }

            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not delete cached clip file {Path}", path);
        }

        return false;
    }
}
