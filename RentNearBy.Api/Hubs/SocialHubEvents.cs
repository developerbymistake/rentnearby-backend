using Microsoft.AspNetCore.SignalR;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Api.Hubs;

// Per-send timeout, retry backoff (one entry = one retry) and the delay used between retries (replaced in tests).
public sealed record SocialSendOptions
{
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public IReadOnlyList<TimeSpan> Backoff { get; init; } = [TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(800), TimeSpan.FromMilliseconds(2000)];
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
}

// Sends the social chat events to the dm_{userId} groups. Events of one flush that share the event name and the SAME payload
// object go out as ONE Clients.Groups(list) call (a 51-member trip line = 1 call); the rest one call each. A failed call is
// retried (timeout per attempt, backoff between); when every retry fails the affected groups get a DmResync hint instead, so a
// lost event is healed by the client sync; groups whose hint also failed go to resyncFailed (the queue re-marks them). Never throws. Called only by the SocialFlushQueue drain, never on the request path.
public sealed class SocialHubEvents(IHubContext<ChatHub> hub, ILogger<SocialHubEvents> logger, SocialSendOptions? options = null, HubConnectionRegistry? registry = null)
{
    private const int ResyncChunk = 200;
    private const int LocalChunk = 1000;
    private static readonly TimeSpan LocalBudget = TimeSpan.FromSeconds(5);
    private const int FallbackJitterMs = 2000;

    private readonly SocialSendOptions _options = options ?? new SocialSendOptions();

    public sealed record Batch(string Event, object Payload, IReadOnlyList<string> Groups);

    public static List<Batch> Group(IReadOnlyCollection<SocialHubEvent> events)
        => events
            .GroupBy(e => (e.Event, Payload: new PayloadKey(e.Payload)))
            .Select(g => new Batch(g.Key.Event, g.Key.Payload.Value, g.Select(e => SocialHubEventNames.Group(e.UserId)).Distinct().ToList()))
            .ToList();

    // True when every batch reached the hub (after retries). The first batch that fails after its retries is the failure budget
    // of the flush: the remaining batches are not tried and ONE jittered resync covers every group not served.
    public async Task<bool> SendNowAsync(IReadOnlyCollection<SocialHubEvent> events, CancellationToken ct = default, Action<IReadOnlySet<string>>? resyncFailed = null)
    {
        List<Batch>? unserved = null;
        foreach (var batch in Group(events)) // batch-loop: one SignalR call per (event, payload)
        {
            if (unserved is null && await SendBatchAsync(batch, ct)) continue;
            (unserved ??= []).Add(batch);
        }

        if (unserved is null) return true;
        foreach (var b in unserved)
            foreach (var _ in b.Groups) ChatMetrics.Failed(b.Event);
        var groups = unserved.SelectMany(b => b.Groups).Distinct().ToList();
        var failed = new HashSet<string>();
        for (var i = 0; i < groups.Count; i += ResyncChunk)
        {
            var chunk = groups.Skip(i).Take(ResyncChunk).ToList();
            if (!await TrySendResyncAsync(chunk, DmResyncReasons.Overflow, FallbackJitterMs)) failed.UnionWith(chunk);
        }

        if (failed.Count > 0) resyncFailed?.Invoke(failed);
        return false;
    }

    // Restart hint for the sockets of THIS instance only (never the other instances behind the backplane); chunked, each chunk
    // gets its own random retryAfterMs, and the whole pass is capped so a shutdown never waits on it.
    public async Task<bool> SendLocalResyncAsync(string reason, int maxJitterMs)
    {
        var ids = registry?.ConnectionIds() ?? [];
        var ok = true;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = 0; i < ids.Count; i += LocalChunk)
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started) > LocalBudget) return false;
            if (!await TrySendResyncAsync(ids.Skip(i).Take(LocalChunk).ToList(), reason, maxJitterMs, byConnection: true)) ok = false;
        }

        return ok;
    }

    // groups == null: every connected client of this instance (all clients when none is registered). Each chunk of groups gets its own random retryAfterMs (0..maxJitterMs).
    public async Task<bool> SendResyncAsync(IReadOnlyList<string>? groups, string reason, int maxJitterMs)
    {
        var ok = true;
        if (groups is null)
        {
            // Everyone: this instance's sockets in chunks, each chunk its own random delay, so 100k clients do not sync in one second.
            var ids = registry?.ConnectionIds() ?? [];
            if (ids.Count == 0) return await TrySendResyncAsync(null, reason, maxJitterMs);
            for (var i = 0; i < ids.Count; i += LocalChunk)
                if (!await TrySendResyncAsync(ids.Skip(i).Take(LocalChunk).ToList(), reason, maxJitterMs, byConnection: true)) ok = false;
            return ok;
        }
        for (var i = 0; i < groups.Count; i += ResyncChunk)
            if (!await TrySendResyncAsync(groups.Skip(i).Take(ResyncChunk).ToList(), reason, maxJitterMs)) ok = false;
        return ok;
    }

    private async Task<bool> SendBatchAsync(Batch batch, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(_options.SendTimeout);
                await hub.Clients.Groups(batch.Groups).SendAsync(batch.Event, batch.Payload, cts.Token);
                foreach (var _ in batch.Groups) ChatMetrics.Delivered(batch.Event);
                return true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "social.hub.send_failed {Event} attempt {Attempt}", batch.Event, attempt + 1);
                if (ct.IsCancellationRequested || attempt >= _options.Backoff.Count) break;
                try
                {
                    await _options.Delay(_options.Backoff[attempt], ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        return false;
    }

    private async Task<bool> TrySendResyncAsync(IReadOnlyList<string>? groups, string reason, int maxJitterMs, bool byConnection = false)
    {
        var payload = new { reason, retryAfterMs = maxJitterMs <= 0 ? 0 : Random.Shared.Next(0, maxJitterMs + 1) };
        try
        {
            using var cts = new CancellationTokenSource(_options.SendTimeout);
            IClientProxy target = groups is null ? hub.Clients.All : byConnection ? hub.Clients.Clients(groups) : hub.Clients.Groups(groups);
            await target.SendAsync(SocialHubEventNames.DmResync, payload, cts.Token);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "social.hub.resync_failed {Reason}", reason);
            return false;
        }
    }

    // Reference identity: producers build one payload per message and hand the same object to every member.
    private readonly struct PayloadKey(object value) : IEquatable<PayloadKey>
    {
        public object Value { get; } = value;

        public bool Equals(PayloadKey other) => ReferenceEquals(Value, other.Value);

        public override bool Equals(object? obj) => obj is PayloadKey k && Equals(k);

        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Value);
    }
}

// Contract 3.1: ends the ChatHub sockets of a user after a logout, role change, admin pause or account deletion.
public sealed class HubSessionRevoker(IHubRevokeBus bus) : IHubSessionRevoker
{
    public Task RevokeAsync(Guid userId, string reason) => bus.PublishAsync(userId, reason);
}
