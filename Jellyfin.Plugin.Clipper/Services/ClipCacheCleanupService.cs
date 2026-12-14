using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Services;

/// <summary>
/// Periodically evicts expired and over-quota clip files from Jellyfin's clipper cache directory.
/// </summary>
public sealed class ClipCacheCleanupService : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(2);
    private readonly IClipStore _clipStore;
    private readonly ILogger<ClipCacheCleanupService> _logger;

    public ClipCacheCleanupService(
        IClipStore clipStore,
        ILogger<ClipCacheCleanupService> logger)
    {
        _clipStore = clipStore ?? throw new ArgumentNullException(nameof(clipStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial startup sweep cleans any orphaned temp clips left over from a previous server run.
        try
        {
            var removed = _clipStore.CleanupExpiredAndEnforceQuota(removeOrphanedFiles: true);
            if (removed > 0)
            {
                _logger.LogInformation("Clipper startup cache sweep removed {Count} stale file(s).", removed);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Clipper startup cache cleanup failed.");
        }

        using var timer = new PeriodicTimer(SweepInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    break;
                }

                var removed = _clipStore.CleanupExpiredAndEnforceQuota(removeOrphanedFiles: true);
                if (removed > 0)
                {
                    _logger.LogDebug("Clipper periodic sweep cleaned {Count} expired/evicted item(s).", removed);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Clipper periodic cache cleanup error.");
            }
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _clipStore.CancelAllActive();
        return base.StopAsync(cancellationToken);
    }
}
