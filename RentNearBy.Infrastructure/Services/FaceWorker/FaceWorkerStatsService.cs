using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

public sealed class FaceWorkerStatsService(
    IFaceWorkStore store, IOptions<FaceWorkerOptions> worker, IOptions<FaceOptions> face, FaceWorkerMetrics metrics, ILogger<FaceWorkerStatsService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(worker.Value.StatsEverySeconds));
            while (await timer.WaitForNextTickAsync(stoppingToken)) await LogOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task LogOnceAsync(CancellationToken ct)
    {
        try
        {
            var stats = await store.StatsAsync(Math.Max(1, face.Value.QueueMax), ct);
            var total = metrics.Percentiles(FaceWorkerMetrics.TotalStage);
            logger.LogInformation(
                "face.worker.stats queued={Queued} oldest_queued_s={Oldest} running={Running} claimed={Claimed} passed={Passed} rejected={Rejected} dead={Dead} retried={Retried} deferred={Deferred} stale_requeued={Stale} lost={Lost} claim_failed={ClaimFailed} total_ms_p50={P50:F0} p95={P95:F0} p99={P99:F0} stages={Stages}",
                stats.Queued, stats.OldestQueuedSeconds, stats.Running, metrics.Claimed, metrics.Passed, metrics.Rejected, metrics.DeadLettered, metrics.Retried,
                metrics.Deferred, metrics.StaleRequeued, metrics.Lost, metrics.ClaimFailures, total.P50, total.P95, total.P99,
                string.Join(',', metrics.Stages.Where(s => s != FaceWorkerMetrics.TotalStage).Order().Select(s => $"{s}:{metrics.Percentiles(s).P95:F0}")));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("face.worker.stats_failed {Error}", ex.GetType().Name);
        }
    }
}
