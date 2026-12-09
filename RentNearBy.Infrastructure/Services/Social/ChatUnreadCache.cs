using System.Collections.Concurrent;
using RentNearBy.Core.DTOs.Social;

namespace RentNearBy.Infrastructure.Services.Social;

// The whole-user chat unread total of the room list, kept in process for a few seconds and shared by the requests of one burst
// (the three bucket calls of a list open, every filter tap, every page): one computation per user per TTL, concurrent misses join
// the one in flight. Every writer of a count drops the user's entry AFTER its commit (SocialAfterCommit flush, the user's own read,
// block and unblock); a computation that began before an invalidation never stores its result (generation check), so the badge is
// never older than TTL and never survives the user's own read. With several instances (Chat:Backplane:RedisConnection) every
// invalidation is also published on a Redis channel (IUnreadInvalidationSignal) so the other instances drop theirs; without Redis
// it stays process-local. The TTL bounds anything a writer path or a lost message missed.
public static class ChatUnreadCache
{
    public const int TtlMilliseconds = 5000;
    private const int MaxEntries = 50_000;

    private sealed class Entry
    {
        public long Gen;
        public long Epoch;
        public long PendingEpoch;
        public ChatUnreadDto? Value;
        public long ExpiresAt;
        public Task<ChatUnreadDto>? Pending;
        public bool Dead;
    }

    private static readonly ConcurrentDictionary<Guid, Entry> Entries = new();
    // Bumped by InvalidateAll (an official message sent or deleted changes every traveller's total): any entry or pending load of an older epoch is stale.
    private static long _epoch;
    private static int _count;
    private static long _lastSweep;

    public static async Task<ChatUnreadDto> GetAsync(Guid user, Func<CancellationToken, Task<ChatUnreadDto>> load, CancellationToken ct = default)
    {
        Entry e;
        Task<ChatUnreadDto> task = null!;
        var owner = false;
        var overflow = false;
        while (true)
        {
            if (!Entries.TryGetValue(user, out e!))
            {
                if (Volatile.Read(ref _count) >= MaxEntries) Sweep();
                if (Volatile.Read(ref _count) >= MaxEntries)
                {
                    overflow = true;
                    break;
                }
                var fresh = new Entry();
                if (Entries.TryAdd(user, fresh))
                {
                    Interlocked.Increment(ref _count);
                    e = fresh;
                }
                else continue;
            }
            lock (e)
            {
                if (e.Dead) continue;
                var epoch = Volatile.Read(ref _epoch);
                if (e.Value is { } v && e.Epoch == epoch && Environment.TickCount64 < e.ExpiresAt) return v;
                if (e.Pending is { IsCompleted: false } p && e.PendingEpoch == epoch)
                {
                    task = p;
                    owner = false;
                }
                else
                {
                    task = Run(e, e.Gen, epoch, load, ct);
                    e.Pending = task;
                    e.PendingEpoch = epoch;
                    owner = true;
                }
            }
            break;
        }
        if (overflow) return await load(ct);
        if (owner) return await task;
        try
        {
            return await task.WaitAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return await load(ct);
        }
    }

    private static async Task<ChatUnreadDto> Run(Entry e, long gen, long epoch, Func<CancellationToken, Task<ChatUnreadDto>> load, CancellationToken ct)
    {
        var value = await load(ct);
        lock (e)
        {
            if (e.Gen == gen && epoch == Volatile.Read(ref _epoch))
            {
                e.Value = value;
                e.Epoch = epoch;
                e.ExpiresAt = Environment.TickCount64 + TtlMilliseconds;
            }
        }
        return value;
    }

    // Set only when the Redis backplane is configured: every invalidation is also announced to the other instances.
    public static volatile IUnreadInvalidationSignal? Signal;

    // Every user's entry on this instance and, through the signal (Guid.Empty = all), on the other instances.
    public static void InvalidateAll()
    {
        Interlocked.Increment(ref _epoch);
        Signal?.Publish([Guid.Empty]);
    }

    public static void Invalidate(Guid user)
    {
        InvalidateOne(user);
        Signal?.Publish([user]);
    }

    public static void Invalidate(params Guid[] users) => Invalidate((IEnumerable<Guid>)users);

    public static void Invalidate(IEnumerable<Guid> users)
    {
        var list = users as IReadOnlyCollection<Guid> ?? users.ToList();
        foreach (var u in list) InvalidateOne(u);
        if (list.Count > 0) Signal?.Publish(list);
    }

    // An invalidation that came from another instance: drop locally, never re-announce.
    public static void InvalidateLocal(IEnumerable<Guid> users)
    {
        foreach (var u in users)
            if (u == Guid.Empty) Interlocked.Increment(ref _epoch);
            else InvalidateOne(u);
    }

    private static void InvalidateOne(Guid user)
    {
        if (!Entries.TryGetValue(user, out var e)) return;
        lock (e)
        {
            e.Gen++;
            e.Value = null;
            e.Pending = null;
        }
    }

    internal static void Reset()
    {
        Entries.Clear();
        Volatile.Write(ref _count, 0);
        Volatile.Write(ref _lastSweep, 0);
    }

    internal static int Count => Volatile.Read(ref _count);

    internal static int MaxEntriesForTests => MaxEntries;

    private static void Sweep()
    {
        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _lastSweep);
        if (last != 0 && now - last < 1000) return;
        if (Interlocked.CompareExchange(ref _lastSweep, now, last) != last) return;
        foreach (var (id, e) in Entries)
        {
            bool dead;
            lock (e)
            {
                dead = e.Pending is not { IsCompleted: false } && (e.Value is null || now >= e.ExpiresAt || e.Epoch != Volatile.Read(ref _epoch));
                if (dead) e.Dead = true;
            }
            if (dead && Entries.TryRemove(id, out _)) Interlocked.Decrement(ref _count);
        }
    }
}
