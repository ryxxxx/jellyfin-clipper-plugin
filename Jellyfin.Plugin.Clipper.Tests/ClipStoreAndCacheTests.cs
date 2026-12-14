using Jellyfin.Plugin.Clipper.Configuration;
using Jellyfin.Plugin.Clipper.Models;
using Jellyfin.Plugin.Clipper.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public class ClipStoreAndCacheTests : IDisposable
{
    private readonly string _cacheDir;

    public ClipStoreAndCacheTests()
    {
        _cacheDir = Path.Combine(Path.GetTempPath(), "clipper-store-tests-" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_cacheDir))
            {
                Directory.Delete(_cacheDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public void TryRegisterJob_GeneratesGuidPathInsideCacheDirectoryAndBlocksTraversal()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var store = new ClipStore(_cacheDir, () => new PluginConfiguration(), clock, NullLogger<ClipStore>.Instance);

        var ok = store.TryRegisterJob(Guid.NewGuid(), Guid.NewGuid(), ClipFormat.Mp4, "Clip_00-00-00.mp4", out var job, out _);
        Assert.True(ok);
        Assert.NotNull(job);
        Assert.StartsWith(Path.GetFullPath(_cacheDir), job!.FilePath, StringComparison.Ordinal);
        Assert.Equal($"{job.ClipId:N}.mp4", Path.GetFileName(job.FilePath));

        Assert.Throws<ArgumentException>(() => store.GetSafeTempFilePath(job.ClipId, "../escape.ass"));
        Assert.Throws<ArgumentException>(() => store.GetSafeTempFilePath(job.ClipId, "sub/escape.ass"));
    }

    [Fact]
    public void CleanupExpired_DeletesClipsPastTtlAndPreservesFreshClips()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var config = new PluginConfiguration { CacheTtlMinutes = 30 };
        var store = new ClipStore(_cacheDir, () => config, clock, NullLogger<ClipStore>.Instance);
        var userId = Guid.NewGuid();

        Assert.True(store.TryRegisterJob(userId, Guid.NewGuid(), ClipFormat.Mp4, "Old.mp4", out var oldJob, out _));
        File.WriteAllBytes(oldJob!.FilePath, new byte[1024]);
        oldJob.MarkCompleted(1024, clock.GetUtcNow(), TimeSpan.FromMinutes(30));

        // Advance 20 minutes and create a second clip
        clock.Advance(TimeSpan.FromMinutes(20));
        Assert.True(store.TryRegisterJob(userId, Guid.NewGuid(), ClipFormat.Gif, "New.gif", out var newJob, out _));
        File.WriteAllBytes(newJob!.FilePath, new byte[1024]);
        newJob.MarkCompleted(1024, clock.GetUtcNow(), TimeSpan.FromMinutes(30));

        // Advance 15 more minutes (t=35m: oldJob expired at t=30m, newJob expires at t=50m)
        clock.Advance(TimeSpan.FromMinutes(15));
        var removed = store.CleanupExpiredAndEnforceQuota();

        Assert.Equal(1, removed);
        Assert.False(File.Exists(oldJob.FilePath));
        Assert.True(File.Exists(newJob.FilePath));
        Assert.Equal(ClipAccessStatus.NotFound, store.GetForUser(oldJob.ClipId, userId).Status);
        Assert.Equal(ClipAccessStatus.Allowed, store.GetForUser(newJob.ClipId, userId).Status);
    }

    [Fact]
    public void EnforceQuota_EvictsLeastRecentlyAccessedCompletedClipsFirst()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        // Min clamped quota is 64 MB; write three 30 MB sparse files (90 MB total) to trigger eviction of 1 file -> 60 MB <= 64 MB
        var config = new PluginConfiguration { MaxCacheSizeMb = 64, CacheTtlMinutes = 60 };
        var store = new ClipStore(_cacheDir, () => config, clock, NullLogger<ClipStore>.Instance);
        var user1 = Guid.NewGuid();
        var user2 = Guid.NewGuid();
        var user3 = Guid.NewGuid();

        var job1 = RegisterAndCompleteWithSize(store, user1, 30L * 1024 * 1024, clock);
        clock.Advance(TimeSpan.FromMinutes(1));
        var job2 = RegisterAndCompleteWithSize(store, user2, 30L * 1024 * 1024, clock);
        clock.Advance(TimeSpan.FromMinutes(1));
        var job3 = RegisterAndCompleteWithSize(store, user3, 30L * 1024 * 1024, clock);

        // Touch job1 so job2 becomes the oldest least-recently-accessed clip!
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(ClipAccessStatus.Allowed, store.GetForUser(job1.ClipId, user1).Status);

        var evicted = store.CleanupExpiredAndEnforceQuota();

        Assert.Equal(1, evicted);
        Assert.False(File.Exists(job2.FilePath));
        Assert.True(File.Exists(job1.FilePath));
        Assert.True(File.Exists(job3.FilePath));
    }

    [Fact]
    public void DeleteOrCancelForUser_CancelsActiveJobAndRemovesTempFiles()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var store = new ClipStore(_cacheDir, () => new PluginConfiguration(), clock, NullLogger<ClipStore>.Instance);
        var userId = Guid.NewGuid();

        Assert.True(store.TryRegisterJob(userId, Guid.NewGuid(), ClipFormat.Gif, "Loop.gif", out var job, out _));
        var tempSub = store.GetSafeTempFilePath(job!.ClipId, "sub.ass");
        File.WriteAllText(tempSub, "temp");

        var deleteResult = store.DeleteOrCancelForUser(job.ClipId, userId);

        Assert.Equal(ClipAccessStatus.Allowed, deleteResult.Status);
        Assert.True(job.CancellationSource.IsCancellationRequested);
        Assert.False(File.Exists(tempSub));

        // User can now immediately register a new clip
        Assert.True(store.TryRegisterJob(userId, Guid.NewGuid(), ClipFormat.Mp4, "Next.mp4", out _, out _));
    }

    [Fact]
    public void StartupSweep_DeletesOrphanedCacheFiles()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var store = new ClipStore(_cacheDir, () => new PluginConfiguration(), clock, NullLogger<ClipStore>.Instance);

        var orphanPath = Path.Combine(store.CacheDirectory, $"{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(orphanPath, [1, 2, 3]);

        var removed = store.CleanupExpiredAndEnforceQuota(removeOrphanedFiles: true);

        Assert.Equal(1, removed);
        Assert.False(File.Exists(orphanPath));
    }

    private static ClipJobRecord RegisterAndCompleteWithSize(
        ClipStore store,
        Guid userId,
        long sizeBytes,
        TestTimeProvider clock)
    {
        Assert.True(store.TryRegisterJob(userId, Guid.NewGuid(), ClipFormat.Mp4, "Clip.mp4", out var job, out _));
        using (var fs = new FileStream(job!.FilePath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(sizeBytes);
        }

        job.MarkCompleted(sizeBytes, clock.GetUtcNow(), TimeSpan.FromMinutes(60));
        return job;
    }

    private sealed class TestTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
