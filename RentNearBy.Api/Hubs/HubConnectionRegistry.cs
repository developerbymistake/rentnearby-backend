using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

namespace RentNearBy.Api.Hubs;

// In-process registry of live ChatHub connections per user (contract 3.1): caps a user at MaxPerUser sockets (the
// least recently active goes) and finds a user's connections for group changes. It holds this instance's sockets only;
// a revoke reaches the other instances through IHubRevokeBus.
public sealed class HubConnectionRegistry
{
    public const int MaxPerUser = 5;
    public const string EvictedEvent = "ConnectionEvicted";

    private sealed class UserConnections
    {
        public readonly Dictionary<string, Entry> Live = new();
    }

    private sealed class Entry(HubCallerContext context, long order)
    {
        public readonly HubCallerContext Context = context;
        public readonly long Order = order;
        public long Activity = order;
    }

    private readonly ConcurrentDictionary<Guid, UserConnections> _byUser = new();
    private long _order;
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Add(Guid userId, HubCallerContext context) => AddOrEvict(userId, context);

    // Adds the connection; returns the connections that fell out of the cap (least recently active first) for the caller to abort.
    public IReadOnlyList<HubCallerContext> AddOrEvict(Guid userId, HubCallerContext context)
    {
        while (true)
        {
            var user = _byUser.GetOrAdd(userId, _ => new UserConnections());
            lock (user)
            {
                // A concurrent Remove may have dropped this (now empty) entry from the map: take the live one.
                if (!_byUser.TryGetValue(userId, out var current) || !ReferenceEquals(current, user)) continue;
                if (user.Live.TryAdd(context.ConnectionId, new Entry(context, Interlocked.Increment(ref _order))))
                    Interlocked.Increment(ref _count);
                if (user.Live.Count <= MaxPerUser) return [];
                var evicted = user.Live.Values.OrderBy(v => v.Activity).ThenBy(v => v.Order).Take(user.Live.Count - MaxPerUser).Select(v => v.Context).ToList();
                foreach (var gone in evicted)
                    if (user.Live.Remove(gone.ConnectionId)) Interlocked.Decrement(ref _count);
                return evicted;
            }
        }
    }

    // A heartbeat or an invocation of this connection: it becomes the most recently active one.
    public void Touch(Guid userId, string connectionId)
    {
        if (!_byUser.TryGetValue(userId, out var user)) return;
        lock (user)
            if (user.Live.TryGetValue(connectionId, out var entry)) entry.Activity = Interlocked.Increment(ref _order);
    }

    public void Remove(Guid userId, string connectionId)
    {
        if (!_byUser.TryGetValue(userId, out var user)) return;
        lock (user)
        {
            if (user.Live.Remove(connectionId)) Interlocked.Decrement(ref _count);
            if (user.Live.Count == 0) _byUser.TryRemove(new KeyValuePair<Guid, UserConnections>(userId, user));
        }
    }

    // Every connection id of this instance (snapshot), for hints that must not cross the backplane.
    public IReadOnlyList<string> ConnectionIds()
    {
        var ids = new List<string>(Count);
        foreach (var user in _byUser.Values)
            lock (user) ids.AddRange(user.Live.Keys);
        return ids;
    }

    // Every connection of this instance with its user (snapshot), for the session sweep.
    public IReadOnlyList<(Guid UserId, HubCallerContext Context)> Snapshot()
    {
        var all = new List<(Guid, HubCallerContext)>(Count);
        foreach (var (userId, user) in _byUser)
            lock (user) all.AddRange(user.Live.Values.Select(v => (userId, v.Context)));
        return all;
    }

    public IReadOnlyList<HubCallerContext> Of(Guid userId)
    {
        if (!_byUser.TryGetValue(userId, out var user)) return [];
        lock (user) return user.Live.Values.OrderBy(v => v.Order).Select(v => v.Context).ToList();
    }
}
