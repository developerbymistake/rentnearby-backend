using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

namespace RentNearBy.Api.Hubs;

// In-process registry of live ChatHub connections per user (contract 3.1): ends a revoked session's sockets, caps a
// user at MaxPerUser sockets (the oldest goes) and finds a user's connections for group changes.
// Single API instance only (like AppTabCache); a scale-out needs a backplane.
public sealed class HubConnectionRegistry
{
    public const int MaxPerUser = 5;

    private sealed class UserConnections
    {
        public readonly Dictionary<string, (HubCallerContext Context, long Order)> Live = new();
    }

    private readonly ConcurrentDictionary<Guid, UserConnections> _byUser = new();
    private long _order;
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Add(Guid userId, HubCallerContext context) => AddOrEvict(userId, context);

    // Adds the connection; returns the connections that fell out of the cap (oldest first) for the caller to abort.
    public IReadOnlyList<HubCallerContext> AddOrEvict(Guid userId, HubCallerContext context)
    {
        while (true)
        {
            var user = _byUser.GetOrAdd(userId, _ => new UserConnections());
            lock (user)
            {
                // A concurrent Remove may have dropped this (now empty) entry from the map: take the live one.
                if (!_byUser.TryGetValue(userId, out var current) || !ReferenceEquals(current, user)) continue;
                if (user.Live.TryAdd(context.ConnectionId, (context, Interlocked.Increment(ref _order))))
                    Interlocked.Increment(ref _count);
                if (user.Live.Count <= MaxPerUser) return [];
                var evicted = user.Live.Values.OrderBy(v => v.Order).Take(user.Live.Count - MaxPerUser).Select(v => v.Context).ToList();
                foreach (var gone in evicted)
                    if (user.Live.Remove(gone.ConnectionId)) Interlocked.Decrement(ref _count);
                return evicted;
            }
        }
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

    public IReadOnlyList<HubCallerContext> Of(Guid userId)
    {
        if (!_byUser.TryGetValue(userId, out var user)) return [];
        lock (user) return user.Live.Values.OrderBy(v => v.Order).Select(v => v.Context).ToList();
    }
}
