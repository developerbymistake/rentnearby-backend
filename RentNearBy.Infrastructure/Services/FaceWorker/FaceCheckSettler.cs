using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

// Runs AFTER a guarded move changed a row (never on a lost guard): the polled answer in Redis, the end of the user's active lock, the payload,
// then the listeners (user notice, throttled admin push). Every step is best effort: the table already holds the truth and the status route falls back to it.
public interface IFaceCheckSettler
{
    Task SettleAsync(Guid userId, Guid checkId, string idempotencyKey, string checkState, string? reasonCode = null);
}

public interface IFaceSettledListener
{
    Task OnSettledAsync(Guid userId, Guid checkId, string checkState, CancellationToken ct);
}

public sealed class FaceCheckSettler(
    IServiceScopeFactory scopes, IFaceSessionStore sessions, IEnumerable<IFaceSettledListener> listeners, IOptions<FaceOptions> options,
    ILogger<FaceCheckSettler> logger, TimeProvider? clock = null, IRateLimitService? limiter = null) : IFaceCheckSettler
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task SettleAsync(Guid userId, Guid checkId, string idempotencyKey, string checkState, string? reasonCode = null)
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
            await sessions.SetResultAsync(checkId, new FaceResult(userId, FaceUserStates.Of(checkState), left, next, FaceHints.Of(checkState, reasonCode)), TimeSpan.FromSeconds(o.ResultTtlSeconds));
        }, "result", checkId);
        if (FaceRules.TryParseKey(idempotencyKey, out var sessionId, out _))
            await Safe(() => sessions.ReleaseActiveAsync(userId, sessionId), "active", checkId);
        // A check that ended without an answer costs no try, so it costs no device attempt either.
        if (checkState == FaceCheckStates.Error && limiter is not null)
            await Safe(() => ReleaseDeviceAsync(limiter, checkId), "limit", checkId);
        await Safe(() => sessions.DeletePayloadAsync(checkId), "payload", checkId);
        foreach (var listener in listeners)
            await Safe(() => listener.OnSettledAsync(userId, checkId, checkState, CancellationToken.None), "listener", checkId);
    }

    private async Task ReleaseDeviceAsync(IRateLimitService rate, Guid checkId)
    {
        var payload = await sessions.GetPayloadAsync(checkId);
        if (string.IsNullOrEmpty(payload)) return;
        using var doc = JsonDocument.Parse(payload);
        if (doc.RootElement.TryGetProperty("deviceKey", out var k) && k.GetString() is { } key
            && doc.RootElement.TryGetProperty("deviceToken", out var t) && t.GetString() is { } token)
            await rate.ReleaseAsync(key, token);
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
