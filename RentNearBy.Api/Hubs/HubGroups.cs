using Microsoft.AspNetCore.SignalR;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Api.Hubs;

// Group names and per-connection group state of the ONE socket (ChatHub). Banner and notification events keep their
// names and groups (user_{id}, district_{id}); only the socket they travel on changed.
public static class HubGroups
{
    public const int MaxWatchedOutings = 3;
    private const string DistrictItem = "rnb.district";
    private const string WatchedItem = "rnb.watched";

    public static string User(Guid userId) => $"user_{userId}";

    public static string District(Guid districtId) => $"district_{districtId}";

    // One district per connection: joining another leaves the first.
    public static async Task JoinDistrictAsync(HubCallerContext context, IGroupManager groups, string? districtId)
    {
        if (!Guid.TryParse(districtId, out var id)) return;
        var group = District(id);
        if (context.Items.TryGetValue(DistrictItem, out var held) && held is string old)
        {
            if (old == group) return;
            await groups.RemoveFromGroupAsync(context.ConnectionId, old);
        }
        context.Items[DistrictItem] = group;
        await groups.AddToGroupAsync(context.ConnectionId, group);
    }

    // ONE budget per user (not per socket) for every hub method that reads the database: each call that would run a
    // statement costs one permit, whatever the method.
    public static async Task<bool> ReadAllowedAsync(IRateLimitService limiter, Guid me)
    {
        var limit = OutingRateLimits.WatchOuting(me);
        return (await limiter.CheckAsync(limit.Key, limit.Max, limit.Window)).IsAllowed;
    }

    // The same membership predicate the REST read uses: only the owner or a joined member may watch an outing.
    public static bool MayWatch(OutingRole role) => role is OutingRole.Owner or OutingRole.Joined;

    public static async Task<bool> WatchOutingAsync(
        HubCallerContext context, IGroupManager groups, Guid me, string? tripId, IOutingAccess access, IRateLimitService limiter,
        CancellationToken ct)
    {
        if (!Guid.TryParse(tripId, out var id)) return false;
        var watched = Watched(context);
        lock (watched)
        {
            if (watched.Contains(id)) return true;
        }
        if (!await ReadAllowedAsync(limiter, me)) return false;
        if (!MayWatch(await access.RoleAsync(me, id, ct))) return false;
        Guid? dropped = null;
        lock (watched)
        {
            if (watched.Contains(id)) return true;
            if (watched.Count >= MaxWatchedOutings)
            {
                dropped = watched[0];
                watched.RemoveAt(0);
            }
            watched.Add(id);
        }
        if (dropped is { } gone) await groups.RemoveFromGroupAsync(context.ConnectionId, OutingLive.WatchGroup(gone), ct);
        await groups.AddToGroupAsync(context.ConnectionId, OutingLive.WatchGroup(id), ct);
        return true;
    }

    public static async Task UnwatchOutingAsync(HubCallerContext context, IGroupManager groups, string? tripId)
    {
        if (!Guid.TryParse(tripId, out var id)) return;
        Forget(context, id);
        await groups.RemoveFromGroupAsync(context.ConnectionId, OutingLive.WatchGroup(id));
    }

    public static void Forget(HubCallerContext context, Guid tripId)
    {
        var watched = Watched(context);
        lock (watched) watched.Remove(tripId);
    }

    private static List<Guid> Watched(HubCallerContext context)
    {
        lock (context.Items)
        {
            if (context.Items.TryGetValue(WatchedItem, out var held) && held is List<Guid> list) return list;
            var created = new List<Guid>(MaxWatchedOutings);
            context.Items[WatchedItem] = created;
            return created;
        }
    }
}

// Banner and notification senders keep injecting IHubContext<BannerHub> / IHubContext<NotificationHub>; both are this
// view over the ChatHub socket, so every existing event reaches the one connection with its name and group unchanged.
public sealed class MergedHubContext<THub>(IHubContext<ChatHub> chat) : IHubContext<THub> where THub : Hub
{
    public IHubClients Clients => chat.Clients;

    public IGroupManager Groups => chat.Groups;
}

// Sends the watch end to the OTHER instances (the Redis bus); absent without a backplane, where the local sockets are all sockets.
public interface IWatchEndAnnouncer
{
    Task AnnounceWatchEndAsync(Guid userId, Guid tripId);
}

// Ends a user's watch of one outing on the sockets THIS instance holds: forgets it on the connection and leaves the group. Never throws;
// one socket failing never stops the others. Idempotent.
public sealed class LocalWatchEnder(HubConnectionRegistry registry, IHubContext<ChatHub> hub, ILogger<LocalWatchEnder> logger)
{
    public async Task EndAsync(Guid userId, Guid tripId, CancellationToken ct = default)
    {
        foreach (var context in registry.Of(userId)) // batch-loop: at most HubConnectionRegistry.MaxPerUser connections
        {
            try
            {
                HubGroups.Forget(context, tripId);
                await hub.Groups.RemoveFromGroupAsync(context.ConnectionId, OutingLive.WatchGroup(tripId), ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "outing.watch.end_failed {UserId} {TripId}", userId, tripId);
            }
        }
    }
}

// Ends a user's watch of one outing on every socket he has, on every instance (leave, remove, block: after commit). Local first, then
// the announcement to the other instances. Never throws.
public sealed class OutingWatch(LocalWatchEnder local, ILogger<OutingWatch> logger, IWatchEndAnnouncer? announcer = null) : IOutingWatch
{
    internal OutingWatch(HubConnectionRegistry registry, IHubContext<ChatHub> hub, ILogger<OutingWatch> logger, IWatchEndAnnouncer? announcer = null)
        : this(new LocalWatchEnder(registry, hub, Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalWatchEnder>.Instance), logger, announcer)
    {
    }

    public async Task EndAsync(Guid userId, Guid tripId, CancellationToken ct = default)
    {
        await local.EndAsync(userId, tripId, ct);
        if (announcer is null) return;
        try
        {
            await announcer.AnnounceWatchEndAsync(userId, tripId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "outing.watch.announce_failed {UserId} {TripId}", userId, tripId);
        }
    }
}

// Every path that ends a user's sessions calls IHubSessionRevoker after commit; this wrapper first drops the cached
// sessions (sess:{sessionId}), then ends the sockets, so the next request of a revoked session reads the database.
public sealed class SessionEndingRevoker(IHubSessionRevoker? inner, RedisGuarded redis, ILogger<SessionEndingRevoker> logger) : IHubSessionRevoker
{
    public async Task RevokeAsync(Guid userId, string reason)
    {
        try
        {
            await SessionCache.RemoveUserAsync(redis, userId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "session.cache.remove_failed {UserId}", userId);
        }
        if (inner is not null) await inner.RevokeAsync(userId, reason);
    }
}
