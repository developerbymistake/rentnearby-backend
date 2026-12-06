using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Social.Chat;

// BE-SOAK: the real SocialAfterCommit + SocialFlushQueue + SocialHubEvents against an in-memory hub with thousands of subscribers.
// Seq is taken under a room lock and the fan-out is queued after the "commit" with random delays, so enqueue order differs from
// seq order, as on the server. Phase A is a clean, deterministic overflow (hub stuck, no other fault). Phase B is throttled in
// waves the queues can absorb (so it never overflows) and injects 5% failing sends (healed by the retry) and ~1% messages whose
// send fails on every attempt. A lost message counts as covered only by a DmResync whose hub call started AFTER the loss (or by a
// later seq / unread head the client has seen). The client rule is: apply by seq, then page the fake afterSeq store after a
// DmResync or a detected gap. No database, no network, no real clock.
public class SocialFanoutSoakTests
{
    private const int Users = 5_000;
    private const int Rooms = 400;
    private const int MaxMembers = 50;
    private const int SendersPerRoom = 20;
    private const int MessagesPerSender = 2;
    private const int BurstSendersPerRoom = 4; // sent while the hub is stuck
    private const int ShardCapacity = 1000;
    private const int WaveSize = 200; // a message queues at most 2 flushes per shard (DmMessage + DmUnread): 2 x 200 < capacity, so phase B cannot overflow
    private const int PageLimit = 100;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);

    private sealed class MsgPayload(Guid roomId, long seq, bool burst)
    {
        public Guid RoomId { get; } = roomId;
        public long Seq { get; } = seq;
        public bool Burst { get; } = burst;
        public long Ticket { get; set; } // hub tick taken at enqueue, in enqueue order
    }

    private sealed class Room(int index, Guid id, Guid[] members)
    {
        public int Index { get; } = index;
        public Guid Id { get; } = id;
        public Guid[] Members { get; } = members;
        public object Gate { get; } = new();
        public long Head; // the fake afterSeq store: seqs 1..Head are stored (dense, assigned under Gate)
    }

    private sealed class FakeUnread : ISocialUnreadSource
    {
        public Task<IReadOnlyDictionary<Guid, ChatUnreadDto>> CountsAsync(IReadOnlyCollection<Guid> users, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<Guid, ChatUnreadDto>>(users.ToDictionary(u => u, _ => new ChatUnreadDto { Trips = 1, Total = 1 }));
    }

    // Stamps every DmMessage payload with a hub tick taken under a lock together with the enqueue: the enqueue order.
    private sealed class TicketingRealtime(ISocialRealtime inner, FakeHubContext hub) : ISocialRealtime
    {
        private readonly object _gate = new();

        public Task SendAsync(IReadOnlyCollection<SocialHubEvent> events)
        {
            lock (_gate)
            {
                var t = hub.Tick();
                foreach (var e in events)
                    if (e.Event == SocialHubEventNames.DmMessage && e.Payload is MsgPayload mp) mp.Ticket = t;
                return inner.SendAsync(events);
            }
        }
    }

    // The client side of one room: apply by seq, a seq above head + 1 waits in Pending until the hole fills.
    private sealed class Cursor
    {
        public long Head;
        public long Known;
        public HashSet<long> Pending { get; } = [];

        public void Apply(long seq)
        {
            if (seq <= Head) return;
            Pending.Add(seq);
            Drain();
        }

        public void Raise(long to)
        {
            if (to > Head)
            {
                Head = to;
                Pending.RemoveWhere(s => s <= Head);
            }

            Drain();
        }

        private void Drain()
        {
            while (Pending.Remove(Head + 1)) Head++;
        }
    }

    private sealed class View
    {
        public HashSet<(Guid Room, long Seq)> Seen { get; } = [];
        public Dictionary<Guid, Cursor> Rooms { get; } = [];
        public long MaxResyncTick;
        public bool Resynced;
        public int OverflowResyncs;
        public int Duplicates;
        public int OrderViolations;
        public int Delivered;
    }

    private sealed class Rig : IDisposable
    {
        private readonly ApplicationDbContext _db = Db();
        public FakeHubContext Hub { get; } = new();
        public SocialFlushQueue Queue { get; }
        public ISocialRealtime Realtime { get; }
        public ConcurrentDictionary<object, byte> Poison { get; } = new(ReferenceEqualityComparer.Instance);
        public ConcurrentDictionary<(object Payload, FakeHubContext.Subscriber Sub), long> FailTicks { get; } = new();
        public ConcurrentDictionary<(Guid, long), MsgPayload> Msgs { get; } = new();
        public volatile bool RandomFaults;
        public int PoisonPercent;
        private readonly RecordingLiveHints _hints = new();
        private readonly NoticeWriter _notices;
        private readonly FakeUnread _unread = new();

        public Rig()
        {
            _notices = new NoticeWriter(_db);
            Hub.Failed = (ev, arg, targets, tick) =>
            {
                if (ev != SocialHubEventNames.DmMessage || arg is not MsgPayload) return;
                foreach (var t in targets) FailTicks.AddOrUpdate((arg, t), tick, (_, old) => Math.Max(old, tick));
            };
            Hub.Intercept = async (ev, arg, ct) =>
            {
                if (ev == SocialHubEventNames.DmResync) return;
                if (arg is not null && Poison.ContainsKey(arg))
                {
                    throw new InvalidOperationException("poisoned send");
                }

                if (!RandomFaults) return;
                var n = Random.Shared.Next(2000);
                if (n < 100)
                {
                    throw new InvalidOperationException("injected 5% failure");
                }

                if (n < 200) await Task.Yield();
                else if (n == 200) await Task.Delay(1, ct);
            };
            Queue = new SocialFlushQueue(
                new SocialHubEvents(Hub, NullLogger<SocialHubEvents>.Instance, new SocialSendOptions { SendTimeout = TimeSpan.FromMinutes(2), Delay = (_, _) => Task.CompletedTask }),
                NullLogger<SocialFlushQueue>.Instance, null,
                new SocialFlushOptions { Shards = 4, ShardCapacity = ShardCapacity, OverflowPoll = TimeSpan.FromMilliseconds(10), OverflowMinInterval = TimeSpan.Zero, RestartJitterMs = 0 });
            Realtime = new TicketingRealtime(Queue, Hub);
        }

        public async Task SendOne(Room room, int senderIdx, int msgIdx, bool burst)
        {
            await Task.Yield();
            var rng = new Random(HashCode.Combine(room.Index, senderIdx, msgIdx));
            var sender = room.Members[senderIdx % room.Members.Length];
            long seq;
            lock (room.Gate) seq = ++room.Head; // stored under the room lock
            for (var i = rng.Next(0, 4); i > 0; i--) await Task.Yield();
            if (rng.Next(50) == 0) await Task.Delay(rng.Next(1, 4));
            var payload = new MsgPayload(room.Id, seq, burst);
            Msgs[(room.Id, seq)] = payload;
            if (PoisonPercent > 0 && rng.Next(100) < PoisonPercent) Poison[payload] = 0;
            var after = new SocialAfterCommit(_db, Realtime, _hints, _notices, _unread);
            after.AddRange(room.Members.Select(u => new SocialHubEvent(u, SocialHubEventNames.DmMessage, payload, room.Id)));
            after.RoomUnreadFor(room.Id, seq, room.Members.Where(u => u != sender));
            await after.FlushAsync();
        }

        // Tick of the last known moment the message was lost for this subscriber: its enqueue, or the last failed send that targeted him.
        public long LostTick(MsgPayload p, FakeHubContext.Subscriber sub) => Math.Max(p.Ticket, FailTicks.GetValueOrDefault((p, sub)));

        public void Dispose()
        {
            Queue.Dispose();
            _db.Dispose();
        }
    }

    private static readonly ConcurrentDictionary<(Type, string), PropertyInfo?> Props = new();

    private static object? Read(object arg, string name)
        => Props.GetOrAdd((arg.GetType(), name), k => k.Item1.GetProperty(k.Item2))?.GetValue(arg);

    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite()).Options);

    private static async Task QuietAsync(FakeHubContext hub, TimeSpan? quiet = null)
    {
        var window = quiet ?? TimeSpan.FromMilliseconds(600);
        var started = Stopwatch.GetTimestamp();
        var last = -1L;
        var changed = started;
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(80))
        {
            var calls = hub.Calls;
            if (calls != last)
            {
                last = calls;
                changed = Stopwatch.GetTimestamp();
            }
            else if (Stopwatch.GetElapsedTime(changed) > window) return;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Fail("the fan-out never went quiet");
    }

    private static View ViewOf(FakeHubContext.Subscriber sub, IEnumerable<Guid> roomIds)
    {
        var v = new View();
        foreach (var id in roomIds) v.Rooms[id] = new Cursor();
        var lastTicket = 0L;
        foreach (var ev in sub.Snapshot())
        {
            if (ev.Event == SocialHubEventNames.DmResync)
            {
                v.Resynced = true;
                v.MaxResyncTick = Math.Max(v.MaxResyncTick, ev.Tick);
                if (Read(ev.Arg!, "reason") as string == DmResyncReasons.Overflow) v.OverflowResyncs++;
            }
            else if (ev.Event == SocialHubEventNames.DmMessage && ev.Arg is MsgPayload p)
            {
                v.Delivered++;
                if (!v.Seen.Add((p.RoomId, p.Seq))) v.Duplicates++;
                if (p.Ticket < lastTicket) v.OrderViolations++;
                lastTicket = p.Ticket;
                v.Rooms[p.RoomId].Apply(p.Seq);
                v.Rooms[p.RoomId].Known = Math.Max(v.Rooms[p.RoomId].Known, p.Seq);
            }
            else if (ev.Event == SocialHubEventNames.DmUnread && ev.Arg is not null && Read(ev.Arg, "lastSeq") is long lastSeq && Read(ev.Arg, "roomId") is Guid roomId)
                v.Rooms[roomId].Known = Math.Max(v.Rooms[roomId].Known, lastSeq);
        }

        return v;
    }

    // GET messages?afterSeq={head}&limit=N against the fake store: every stored seq above the cursor, in order, paged.
    private static (int Calls, long Filled) FillFromStore(Cursor c, Room room)
    {
        var calls = 0;
        long filled = 0;
        while (true)
        {
            calls++;
            var last = Interlocked.Read(ref room.Head);
            var before = c.Head;
            for (var s = before + 1; s <= last && s <= before + PageLimit; s++) c.Apply(s);
            filled += c.Head - before;
            if (c.Head < last) continue; // hasMore
            c.Raise(last); // the last page reached the head: the cursor moves to LastSeq
            return (calls, filled);
        }
    }

    [Fact]
    public async Task Five_thousand_subscribers_in_four_hundred_rooms_end_with_every_seq_once_and_in_order()
    {
        Assert.True(WaveSize * 2 < ShardCapacity, "phase B must stay below the shard capacity");
        var clock = Stopwatch.StartNew();
        var userIds = Enumerable.Range(0, Users).Select(i => new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1])).ToArray();
        var rnd = new Random(20261206);
        var sets = Enumerable.Range(0, Rooms).Select(_ => new HashSet<int>()).ToList();
        for (var u = 0; u < Users; u++) sets[u % Rooms].Add(u); // everybody is in at least one room
        foreach (var set in sets)
        {
            var target = rnd.Next(2, MaxMembers + 1);
            while (set.Count < target) set.Add(rnd.Next(Users));
        }

        var rooms = sets.Select((s, i) => new Room(i, new Guid(0, 1, (short)i, [0, 0, 0, 0, 0, 0, 0, 2]), s.Select(u => userIds[u]).ToArray())).ToList();
        var roomsOf = userIds.ToDictionary(u => u, _ => new List<Room>());
        foreach (var r in rooms)
            foreach (var u in r.Members) roomsOf[u].Add(r);
        Assert.All(rooms, r => Assert.InRange(r.Members.Length, 2, MaxMembers));

        using var rig = new Rig();
        var hub = rig.Hub;
        var subs = userIds.Select((u, i) => hub.Subscribe("c" + i, SocialHubEventNames.Group(u))).ToArray();
        await rig.Queue.StartAsync(TestContext.Current.CancellationToken);

        // Phase A: the hub is stuck and nothing else is wrong, so the bounded shard queues overflow (drop oldest) and the
        // ONLY possible resync source is the overflow monitor.
        hub.Pause();
        await Task.WhenAll(rooms.SelectMany(r => Enumerable.Range(0, BurstSendersPerRoom).Select(s => rig.SendOne(r, s, 0, burst: true))));
        hub.Resume();
        await QuietAsync(hub);
        var overflowAfterBurst = subs.Count(s => s.Snapshot().Any(e => e.Event == SocialHubEventNames.DmResync && Read(e.Arg!, "reason") as string == DmResyncReasons.Overflow));
        Assert.True(overflowAfterBurst > 0, "the stuck hub must overflow the queues and raise DmResync before any other fault exists");

        // Phase B: faults on, producers throttled to what the consumers drain: one wave, then wait for the fan-out to go quiet.
        rig.RandomFaults = true;
        rig.PoisonPercent = 1;
        var work = rooms.SelectMany(r => Enumerable.Range(0, SendersPerRoom).SelectMany(s =>
                Enumerable.Range(0, MessagesPerSender).Where(m => s >= BurstSendersPerRoom || m > 0).Select(m => (Room: r, Sender: s, Msg: m))))
            .OrderBy(_ => rnd.Next()).ToList();
        for (var i = 0; i < work.Count; i += WaveSize)
        {
            await Task.WhenAll(work.Skip(i).Take(WaveSize).Select(w => rig.SendOne(w.Room, w.Sender, w.Msg, burst: false)));
            await QuietAsync(hub, TimeSpan.FromMilliseconds(100));
        }

        await QuietAsync(hub);
        await rig.Queue.StopAsync(TestContext.Current.CancellationToken);

        Assert.All(rooms, r => Assert.Equal(SendersPerRoom * MessagesPerSender, r.Head));

        long rawDuplicates = 0, orderViolations = 0, lostPairs = 0, lostBurst = 0, lostPoison = 0, silentPairs = 0, delivered = 0, expected = 0;
        long gapFillRooms = 0, gapFilled = 0, gapFillCalls = 0, unrecovered = 0, resyncSubs = 0, overflowResyncs = 0;
        for (var i = 0; i < Users; i++)
        {
            var v = ViewOf(subs[i], roomsOf[userIds[i]].Select(r => r.Id));
            rawDuplicates += v.Duplicates;
            orderViolations += v.OrderViolations;
            delivered += v.Delivered;
            overflowResyncs += v.OverflowResyncs;
            if (v.Resynced) resyncSubs++;
            var detected = false;
            foreach (var r in roomsOf[userIds[i]])
            {
                expected += r.Head;
                var c = v.Rooms[r.Id];
                for (long seq = 1; seq <= r.Head; seq++)
                {
                    if (v.Seen.Contains((r.Id, seq))) continue;
                    lostPairs++;
                    var msg = rig.Msgs[(r.Id, seq)];
                    if (msg.Burst) lostBurst++;
                    else if (rig.Poison.ContainsKey(msg)) lostPoison++;
                    // covered: the client saw this or a later seq or unread head (head < known: a visible gap), or a resync started after the loss
                    var covered = c.Known >= seq || v.MaxResyncTick > rig.LostTick(msg, subs[i]);
                    if (!covered) silentPairs++;
                }

                if (c.Head < r.Head && c.Known > c.Head) detected = true;
            }

            // The client rule: sync after any resync or a seen gap, from the stored seqs; never assume the head.
            if (v.Resynced || detected)
                foreach (var r in roomsOf[userIds[i]])
                {
                    var c = v.Rooms[r.Id];
                    if (c.Head >= r.Head) continue;
                    var (calls, filled) = FillFromStore(c, r);
                    gapFillRooms++;
                    gapFillCalls += calls;
                    gapFilled += filled;
                }

            foreach (var r in roomsOf[userIds[i]])
                if (v.Rooms[r.Id].Head != r.Head) unrecovered++;
        }

        clock.Stop();
        var stats = $"deliveredDmMessage={delivered}/{expected} lostPairs={lostPairs} lostBurst={lostBurst} lostPoison={lostPoison} silent={silentPairs} " +
                    $"gapFillRooms={gapFillRooms} gapFillCalls={gapFillCalls} gapFilled={gapFilled} resyncSubs={resyncSubs} overflowResyncs={overflowResyncs} " +
                    $"overflowSubsAfterBurst={overflowAfterBurst} hubCalls={hub.Calls} ms={clock.ElapsedMilliseconds}";
        Assert.True(lostBurst > 0, "the forced overflow must really lose live events: " + stats);
        Assert.True(lostPoison > 0, "the poisoned sends must really lose live events: " + stats);
        Assert.True(delivered >= expected * 0.85, "too few DmMessage were delivered for the duplicate and order checks to mean much: " + stats);
        Assert.True(rawDuplicates == 0, "duplicate DmMessage delivered: " + stats);
        Assert.True(orderViolations == 0, "a subscriber saw DmMessage out of enqueue order: " + stats);
        Assert.True(silentPairs == 0, "a lost message was neither seen as a gap nor followed by a DmResync started after the loss: " + stats);
        Assert.True(unrecovered == 0, "a subscriber is still missing a seq after the gap-fill: " + stats);
        Assert.True(clock.Elapsed < Budget, "soak too slow: " + stats);
    }

    // A message whose send fails on every attempt falls back to a DmResync; when THAT resync also fails for part of the audience,
    // the production code must retry (re-mark the users) until each of them has a resync that started after the loss.
    [Fact]
    public async Task A_failed_fallback_resync_is_retried_until_every_affected_subscriber_gets_one()
    {
        var userIds = Enumerable.Range(0, 8).Select(i => new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 3])).ToArray();
        var room = new Room(0, new Guid(0, 2, 0, [0, 0, 0, 0, 0, 0, 0, 4]), userIds);
        using var rig = new Rig { PoisonPercent = 100 };
        var subs = userIds.Select((u, i) => rig.Hub.Subscribe("r" + i, SocialHubEventNames.Group(u))).ToArray();
        var doomed = subs.Take(4).ToHashSet();
        var failedOnce = new ConcurrentDictionary<FakeHubContext.Subscriber, byte>();
        rig.Hub.FailTargets = (ev, targets) =>
            ev == SocialHubEventNames.DmResync && targets.Where(doomed.Contains).Count(t => failedOnce.TryAdd(t, 0)) > 0
                ? new InvalidOperationException("injected resync failure")
                : null;
        await rig.Queue.StartAsync(TestContext.Current.CancellationToken);

        await rig.SendOne(room, 0, 0, burst: false); // the only message: every member loses it
        await QuietAsync(rig.Hub);
        await rig.Queue.StopAsync(TestContext.Current.CancellationToken);

        Assert.True(failedOnce.Count > 0, "the hook must really fail a resync, else the test proves nothing");
        var lostFor = (FakeHubContext.Subscriber s) => rig.LostTick(rig.Msgs[(room.Id, 1)], s);
        Assert.All(subs, s => Assert.True(
            ViewOf(s, [room.Id]).MaxResyncTick > lostFor(s),
            "a subscriber never got a DmResync after the failed fallback resync (BE-FANOUT must re-mark the users when the fallback resync fails)"));
    }
}
