using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FacePhotos;
using RentNearBy.Infrastructure.Services.FaceStages;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

public interface IFaceCheckProcessor
{
    Task ProcessAsync(FaceWorkItem claimed, CancellationToken stop);
}

public sealed class FaceCheckProcessor(
    IFaceWorkStore store, IFaceStageRunner runner, IFaceSessionStore sessions, IFaceCheckSettler settler,
    IOptions<FaceWorkerOptions> options, FaceWorkerMetrics metrics, ILogger<FaceCheckProcessor> logger, TimeProvider? clock = null) : IFaceCheckProcessor
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private FaceWorkerOptions O => options.Value;

    public async Task ProcessAsync(FaceWorkItem claimed, CancellationToken stop)
    {
        try
        {
            await RunAsync(claimed, stop);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            logger.LogError("face.check.process_failed {CheckId} {Error}", claimed.CheckId, ex.GetType().Name);
            metrics.OnProcessFailed();
            // The writes failed even after their own retry: hand the row back (delayed, an attempt used) instead of leaving it Running until the stale sweep.
            try
            {
                await store.RequeueAsync(claimed.CheckId, claimed.Attempt, O.MaxAttempts, refund: false, O.RetryDelaySeconds, CancellationToken.None);
            }
            catch (Exception requeue) when (requeue is not OperationCanceledException)
            {
                logger.LogWarning("face.check.requeue_failed {CheckId} {Error}", claimed.CheckId, requeue.GetType().Name);
            }
        }
    }

    // A database blip must not lose a finished run: one more try after a short wait.
    private async Task<T> WriteAsync<T>(Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("face.check.write_retry {Error}", ex.GetType().Name);
            await Task.Delay(TimeSpan.FromMilliseconds(O.WriteRetryMilliseconds), CancellationToken.None);
            return await write();
        }
    }

    private async Task RunAsync(FaceWorkItem claimed, CancellationToken stop)
    {
        var started = _clock.GetTimestamp();
        var stageClock = new FaceStageClock(metrics.RecordStage, _clock);
        string? payload;
        try
        {
            payload = await sessions.GetPayloadAsync(claimed.CheckId);
        }
        catch (FaceStoreUnavailableException)
        {
            await DeferAsync(claimed);
            try { await Task.Delay(TimeSpan.FromSeconds(O.PausedPollSeconds), stop); } catch (OperationCanceledException) { }
            return;
        }

        var item = claimed with { PayloadJson = payload };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(O.CheckTimeoutSeconds));
        FaceStageOutcome outcome;
        try
        {
            outcome = await runner.RunAsync(item, stageClock, timeout.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            await DeferAsync(claimed);
            return;
        }
        catch (Exception ex)
        {
            await FailedAsync(claimed, ex);
            return;
        }

        if (!IsValid(outcome, claimed, out var problem))
        {
            await FailedAsync(claimed, new InvalidOperationException(problem));
            return;
        }

        switch (outcome)
        {
            case FaceStageOutcome.Passed passed:
                if (await WriteAsync(() => store.CompletePassAsync(claimed.CheckId, claimed.Attempt, passed.Data, O.ReviewDays * 86400, CancellationToken.None)))
                {
                    metrics.OnPassed();
                    logger.LogInformation("face.check.passed {CheckId}", claimed.CheckId);
                    await settler.SettleAsync(claimed.UserId, claimed.CheckId, claimed.IdempotencyKey, FaceCheckStates.AwaitingAdmin);
                }
                else metrics.OnLost();
                break;
            case FaceStageOutcome.Rejected rejected:
                await EndAsync(claimed, rejected.State, rejected.ReasonCode, rejected.ModelVersion);
                break;
        }
        metrics.RecordStage(FaceWorkerMetrics.TotalStage, _clock.GetElapsedTime(started).TotalMilliseconds);
    }

    private static bool IsValid(FaceStageOutcome outcome, FaceWorkItem claimed, out string problem)
    {
        problem = string.Empty;
        switch (outcome)
        {
            case FaceStageOutcome.Passed p:
                if (p.Data.Embedding.Length == 0 || p.Data.KeepFramePaths.Count == 0 || string.IsNullOrWhiteSpace(p.Data.ModelVersion) || string.IsNullOrWhiteSpace(p.Data.IntegritySummary))
                    problem = "incomplete pass";
                else if (!float.IsFinite(p.Data.MatchScore) || !float.IsFinite(p.Data.SpoofScore))
                    problem = "score is not a number";
                else if (p.Data.ModelVersion.Length > FaceCheckLimits.ModelVersionMax || p.Data.IntegritySummary.Length > FaceCheckLimits.IntegritySummaryMax)
                    problem = "value too long";
                else if (p.Data.KeepFramePaths.Any(k => !claimed.FramePaths.Contains(k)))
                    problem = "kept frame is not the row's";
                return problem.Length == 0;
            case FaceStageOutcome.Rejected r:
                if (!FaceCheckFinish.IsRejectState(r.State) || string.IsNullOrWhiteSpace(r.ReasonCode) || r.ReasonCode.Length > FaceCheckFinish.ReasonMax
                    || r.ModelVersion?.Length > FaceCheckLimits.ModelVersionMax)
                    problem = "invalid reject";
                return problem.Length == 0;
            default:
                problem = "unknown outcome";
                return false;
        }
    }

    private async Task EndAsync(FaceWorkItem claimed, string state, string reason, string? modelVersion)
    {
        if (await WriteAsync(() => store.FinishRejectedAsync(claimed.CheckId, claimed.Attempt, claimed.UserId, state, reason, modelVersion, CancellationToken.None)))
        {
            if (state == FaceCheckStates.Error)
            {
                metrics.OnDeadLettered();
                logger.LogWarning("face.check.dead_letter {CheckId} {Reason}", claimed.CheckId, reason);
            }
            else
            {
                metrics.OnRejected();
                logger.LogInformation("face.check.rejected {CheckId} {Reason}", claimed.CheckId, reason);
            }
            await settler.SettleAsync(claimed.UserId, claimed.CheckId, claimed.IdempotencyKey, state, reason);
        }
        else metrics.OnLost();
    }

    private async Task FailedAsync(FaceWorkItem claimed, Exception ex)
    {
        // Type, stage and stack only: an exception message can carry stored data.
        logger.LogWarning("face.check.failed {CheckId} {Attempt} {Error} {Stage} {Trace}", claimed.CheckId, claimed.Attempt, ex.GetType().Name,
            (ex as FaceStageUnavailableException)?.Stage ?? "-", ex.StackTrace);
        if (await WriteAsync(() => store.RequeueAsync(claimed.CheckId, claimed.Attempt, O.MaxAttempts, refund: false, O.RetryDelaySeconds, CancellationToken.None)))
        {
            metrics.OnRetried();
            return;
        }
        var reason = ex is FaceStageUnavailableException { Stage: "integrity" } ? FaceReasonCodes.IntegrityDown : FaceReasonCodes.ModelFailed;
        await EndAsync(claimed, FaceCheckStates.Error, reason, null);
    }

    private async Task DeferAsync(FaceWorkItem claimed)
    {
        if (await store.RequeueAsync(claimed.CheckId, claimed.Attempt, O.MaxAttempts, refund: true, 0, CancellationToken.None)) metrics.OnDeferred();
        else metrics.OnLost();
    }
}
