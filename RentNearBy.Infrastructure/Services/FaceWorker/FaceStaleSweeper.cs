using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

public sealed class FaceStaleSweeper(
    IFaceWorkStore store, IFaceCheckSettler settler, IOptions<FaceWorkerOptions> options, FaceWorkerMetrics metrics, ILogger<FaceStaleSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.SweepEverySeconds));
            do
            {
                await SweepOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task SweepOnceAsync(CancellationToken ct)
    {
        var o = options.Value;
        var timeout = TimeSpan.FromSeconds(o.StaleRunningSeconds);
        try
        {
            var requeued = await store.RequeueStaleAsync(timeout, o.MaxAttempts, o.SweepBatch, ct);
            if (requeued.Count > 0)
            {
                metrics.OnStaleRequeued(requeued.Count);
                logger.LogWarning("face.stale.requeued {Count}", requeued.Count);
            }
            foreach (var expired in await store.ExpireQueuedAsync(TimeSpan.FromSeconds(o.QueuedMaxSeconds), o.SweepBatch, ct))
            {
                metrics.OnDeadLettered();
                logger.LogWarning("face.check.queue_expired {CheckId}", expired.CheckId);
                await settler.SettleAsync(expired.UserId, expired.CheckId, expired.IdempotencyKey, FaceCheckStates.Error);
            }
            foreach (var dead in await store.StaleDeadAsync(timeout, o.MaxAttempts, o.SweepBatch, ct))
            {
                if (!await store.FinishRejectedAsync(dead.CheckId, dead.Attempt, dead.UserId, FaceCheckStates.Error, FaceReasonCodes.Error, null, ct)) continue;
                metrics.OnDeadLettered();
                logger.LogWarning("face.check.dead_letter {CheckId} {Reason}", dead.CheckId, FaceReasonCodes.Error);
                await settler.SettleAsync(dead.UserId, dead.CheckId, dead.IdempotencyKey, FaceCheckStates.Error);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("face.stale.sweep_failed {Error}", ex.GetType().Name);
        }
    }
}
