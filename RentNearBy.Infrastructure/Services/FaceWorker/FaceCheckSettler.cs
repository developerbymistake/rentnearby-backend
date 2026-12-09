using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

// Runs AFTER a guarded move changed a row (never on a lost guard): the polled answer in Redis, the end of the user's active lock, the payload,
// then the listeners (user notice, throttled admin push). Every step is best effort: the table already holds the truth and the status route falls back to it.
public interface IFaceCheckSettler
{
    Task SettleAsync(Guid userId, Guid checkId, string idempotencyKey, string checkState);
}

public interface IFaceSettledListener
{
    Task OnSettledAsync(Guid userId, Guid checkId, string checkState, CancellationToken ct);
}

public sealed class FaceCheckSettler(
    IServiceScopeFactory scopes, IFaceSessionStore sessions, IEnumerable<IFaceSettledListener> listeners, IOptions<FaceOptions> options,
    ILogger<FaceCheckSettler> logger, TimeProvider? clock = null) : IFaceCheckSettler
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task SettleAsync(Guid userId, Guid checkId, string idempotencyKey, string checkState)
    {
        var o = options.Value;
        await Safe(async () =>
        {
            int left;
            DateTime? next;
            using (var scope = scopes.CreateScope())
            {
                var times = await scope.ServiceProvider.GetRequiredService<IFaceCheckStore>().TryTimesAsync(userId);
                (left, next) = FaceTries.Compute(times, o.TriesPerDay, _clock.GetUtcNow().UtcDateTime);
            }
            await sessions.SetResultAsync(checkId, new FaceResult(userId, FaceUserStates.Of(checkState), left, next), TimeSpan.FromSeconds(o.ResultTtlSeconds));
        }, "result", checkId);
        if (FaceRules.TryParseKey(idempotencyKey, out var sessionId, out _))
            await Safe(() => sessions.ReleaseActiveAsync(userId, sessionId), "active", checkId);
        await Safe(() => sessions.DeletePayloadAsync(checkId), "payload", checkId);
        foreach (var listener in listeners)
            await Safe(() => listener.OnSettledAsync(userId, checkId, checkState, CancellationToken.None), "listener", checkId);
    }

    private async Task Safe(Func<Task> step, string what, Guid checkId)
    {
        try
        {
            await step();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("face.settle.failed {Step} {CheckId} {Error}", what, checkId, ex.GetType().Name);
        }
    }
}
