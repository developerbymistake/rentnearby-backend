using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

// The claim loop. A slot (Face:WorkerCount) is taken BEFORE a row is claimed, so back-pressure comes from the table depth, never from memory.
// Kill switch off (Face:Enabled or FACE_VERIFY_ENABLED) or no stage runner registered: nothing is claimed; checks already running finish.
public sealed class FaceWorkerService(
    IFaceWorkStore store, IFaceFlags flags, IServiceProvider services, IOptions<FaceOptions> face, IOptions<FaceWorkerOptions> worker,
    FaceWorkerMetrics metrics, ILogger<FaceWorkerService> logger, IFaceReadiness? readiness = null) : BackgroundService
{
    private readonly object _gate = new();
    private readonly List<Task> _running = [];
    private bool _noRunnerLogged;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var slots = new SemaphoreSlim(Math.Max(1, face.Value.WorkerCount));
        var failures = 0;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var step = await StepAsync(slots, stoppingToken);
                failures = step == Step.DbError ? failures + 1 : 0;
                var wait = step switch
                {
                    Step.Claimed => TimeSpan.Zero,
                    Step.Empty => TimeSpan.FromMilliseconds(worker.Value.IdlePollMilliseconds),
                    Step.Paused => TimeSpan.FromSeconds(worker.Value.PausedPollSeconds),
                    _ => Backoff(failures),
                };
                if (wait > TimeSpan.Zero) await Task.Delay(wait, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        await DrainAsync();
    }

    public enum Step { Claimed, Empty, Paused, DbError }

    public async Task<Step> StepAsync(SemaphoreSlim slots, CancellationToken ct)
    {
        if (!await SwitchOnAsync()) return Step.Paused;
        var processor = Processor();
        if (processor is null) return Step.Paused;
        await slots.WaitAsync(ct);
        FaceWorkItem? item;
        try
        {
            item = await store.ClaimAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            slots.Release();
            metrics.OnClaimFailed();
            logger.LogWarning("face.worker.claim_failed {Error}", ex.GetType().Name);
            return Step.DbError;
        }
        catch
        {
            slots.Release();
            throw;
        }
        if (item is null)
        {
            slots.Release();
            return Step.Empty;
        }
        metrics.OnClaimed();
        Track(Task.Run(async () =>
        {
            try { await processor.ProcessAsync(item, ct); }
            finally { slots.Release(); }
        }, CancellationToken.None));
        return Step.Claimed;
    }

    private async Task<bool> SwitchOnAsync()
    {
        try
        {
            return face.Value.Enabled && readiness?.Missing() is null && await flags.VerifyEnabledAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("face.worker.flag_failed {Error}", ex.GetType().Name);
            return false;
        }
    }

    private IFaceCheckProcessor? Processor()
    {
        try
        {
            if (services.GetService<IFaceStageRunner>() is not null) return services.GetRequiredService<IFaceCheckProcessor>();
            if (!_noRunnerLogged)
            {
                _noRunnerLogged = true;
                logger.LogError("face.worker.no_runner: no stage runner is registered, nothing is claimed");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!_noRunnerLogged)
            {
                _noRunnerLogged = true;
                logger.LogError("face.worker.runner_failed {Error}", ex.GetType().Name);
            }
        }
        return null;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (face.Value.Enabled && services.GetService<IFaceStageRunner>() is not null) _ = services.GetRequiredService<IFaceCheckProcessor>();
        await base.StartAsync(cancellationToken);
    }

    private void Track(Task task)
    {
        lock (_gate)
        {
            _running.RemoveAll(t => t.IsCompleted);
            _running.Add(task);
        }
    }

    private async Task DrainAsync()
    {
        Task[] pending;
        lock (_gate) pending = _running.Where(t => !t.IsCompleted).ToArray();
        if (pending.Length == 0) return;
        await Task.WhenAny(Task.WhenAll(pending), Task.Delay(TimeSpan.FromSeconds(worker.Value.ShutdownGraceSeconds)));
    }

    private TimeSpan Backoff(int failures)
    {
        var seconds = Math.Min(worker.Value.DbBackoffMaxSeconds, Math.Pow(2, Math.Min(failures, 10)));
        return TimeSpan.FromSeconds(Math.Max(1, seconds));
    }
}
