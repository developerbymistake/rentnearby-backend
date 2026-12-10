using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Api.Services;

// Realtime hints on the one ChatHub socket (groups user_{id} and the watch group outing_{id}). Ids only; best effort, never
// throws: the commit already happened. Every method only enqueues on a bounded queue (10,000, drop-oldest, counted) and returns
// at once (R-M18): the Redis gate round trip and the hub send run on the one background reader, never on the request.
// Watch-group hints are coalesced per (trip, scope) by LiveHintGate, with one trailing hint at the end of a refused window.
public sealed class BuddyLiveHints(IHubContext<ChatHub> hub, LiveHintGate gate, ILogger<BuddyLiveHints> logger)
    : BackgroundService, IBuddyLiveHints
{
    public const string TripViewChanged = "TripViewChanged";
    public const string TripExpensesChanged = "TripExpensesChanged";
    public const string SocialChanged = "SocialChanged";
    public const int Capacity = 10_000;

    private static readonly Meter Meter = new("RentNearBy.Outings");
    private static readonly Counter<long> Dropped = Meter.CreateCounter<long>("hub.hint.dropped");

    // Groups = null: the watch group of TripId (gated); else the user groups.
    private sealed record Hint(string EventName, object Payload, IReadOnlyList<string>? Groups, Guid TripId, string Scope);

    private readonly Channel<Hint> _channel = Channel.CreateBounded<Hint>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
        _ => Dropped.Add(1));

    // A hint refused inside the window leaves ONE trailing hint at its end, so the last change is never lost.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid, string), byte> _trailing = new();

    public Task TripViewChangedAsync(Guid tripId, IReadOnlyCollection<Guid> userIds)
        => ToUsers(userIds, TripViewChanged, new { tripId });

    public Task TripExpensesChangedAsync(Guid tripId, long balancesVersion, IReadOnlyCollection<Guid> userIds)
        => ToUsers(userIds, TripExpensesChanged, new { tripId, balancesVersion });

    public Task TripExpenseRequestsChangedAsync(Guid tripId, IReadOnlyCollection<Guid> userIds)
        => ToUsers(userIds, TripExpensesChanged, new { tripId });

    public Task PlanChangedAsync(Guid? tripId, string scope, IReadOnlyCollection<Guid> userIds)
        => ToUsers(userIds, OutingLive.Event, new PlanChangedDto { TripId = tripId, Scope = scope });

    public Task SocialChangedAsync(string scope, IReadOnlyCollection<Guid> userIds)
        => ToUsers(userIds, SocialChanged, new { scope });

    public Task PlanWatchersAsync(Guid tripId, string scope)
    {
        _channel.Writer.TryWrite(new Hint(OutingLive.Event, new PlanChangedDto { TripId = tripId, Scope = scope }, null, tripId, scope));
        return Task.CompletedTask;
    }

    private Task ToUsers(IReadOnlyCollection<Guid> userIds, string eventName, object payload)
    {
        if (userIds.Count == 0) return Task.CompletedTask;
        _channel.Writer.TryWrite(new Hint(eventName, payload, userIds.Distinct().Select(HubGroups.User).ToList(), Guid.Empty, string.Empty));
        return Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var hint in _channel.Reader.ReadAllAsync(stoppingToken))
                await DeliverAsync(hint);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("buddy.hint.queue_stopped");
        }
    }

    private async Task DeliverAsync(Hint hint)
    {
        try
        {
            if (hint.Groups is { } groups)
            {
                await hub.Clients.Groups(groups).SendAsync(hint.EventName, hint.Payload);
                return;
            }
            if (await gate.PassAsync(hint.TripId, hint.Scope))
            {
                await WatchersAsync(hint.TripId, hint.Scope);
                return;
            }
            if (!_trailing.TryAdd((hint.TripId, hint.Scope), 0)) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(OutingRateLimits.HintGateMilliseconds);
                _trailing.TryRemove((hint.TripId, hint.Scope), out _);
                await WatchersAsync(hint.TripId, hint.Scope);
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "buddy.hint.failed {Event}", hint.EventName);
        }
    }

    private async Task WatchersAsync(Guid tripId, string scope)
    {
        try
        {
            await hub.Clients.Group(OutingLive.WatchGroup(tripId)).SendAsync(OutingLive.Event, new PlanChangedDto { TripId = tripId, Scope = scope });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "outing.hint.failed {Scope}", scope);
        }
    }
}
