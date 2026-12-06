using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Social.Chat;

// Behaviour of the pending-marker push repair against fakes. The SQL (marker insert in the message transaction, the pending query,
// RoomFanSql, the atomic claim-then-insert statement, the advisory lock) is not run here: unproven locally, it needs a database.
[Collection(RentNearBy.Tests.Support.ChatProcessStateCollection.Name)]
public class ChatPushSweepJobTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Clock(DateTime utc) : TimeProvider
    {
        public DateTime Utc = utc;
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(Utc, DateTimeKind.Utc));
    }

    private sealed class Lock : IAsyncDisposable
    {
        public bool Disposed;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class FakeStore : IChatPushSweepStore, IChatPushClaim
    {
        public bool Locked = true;
        public readonly List<PendingPush> Markers = [];
        public readonly Dictionary<(Guid, long), List<SocialChatService.FanRow>> Fan = new();
        public readonly HashSet<string> Outbox = [];
        public readonly List<PushSpec> Pushed = [];
        public readonly ConcurrentBag<(Guid Room, long Seq)> FanCalls = [];
        public int PendingCalls, ExpireCalls, PushCalls, PendingFailures, PushFailures;
        public bool SettleLost;
        public readonly HashSet<Guid> FailRooms = [];
        public Lock Gate = new();

        public Task<IAsyncDisposable?> TryLockAsync(CancellationToken ct) => Task.FromResult<IAsyncDisposable?>(Locked ? Gate : null);

        public Task<int> ExpireAsync(DateTime olderThanUtc, CancellationToken ct)
        {
            ExpireCalls++;
            return Task.FromResult(Markers.RemoveAll(m => m.MarkerAt < olderThanUtc));
        }

        public Task<IReadOnlyList<PendingPush>> PendingAsync(PendingCursor after, DateTime toUtc, int limit, CancellationToken ct)
        {
            PendingCalls++;
            if (PendingFailures > 0) { PendingFailures--; throw new InvalidOperationException("db"); }
            IReadOnlyList<PendingPush> r = Markers
                .Where(m => m.MarkerAt <= toUtc && Cmp(PendingCursor.From(m), after) > 0)
                .OrderBy(m => m.MarkerAt).ThenBy(m => m.RoomId).ThenBy(m => m.Seq).Take(limit).ToList();
            return Task.FromResult(r);
        }

        private static int Cmp(PendingCursor a, PendingCursor b)
            => a.At != b.At ? a.At.CompareTo(b.At) : a.RoomId != b.RoomId ? a.RoomId.CompareTo(b.RoomId) : a.Seq.CompareTo(b.Seq);

        public Task<IReadOnlyList<SocialChatService.FanRow>> FanAsync(PendingPush message, CancellationToken ct)
        {
            FanCalls.Add((message.RoomId, message.Seq));
            return Task.FromResult<IReadOnlyList<SocialChatService.FanRow>>(Fan.TryGetValue((message.RoomId, message.Seq), out var rows) ? rows : []);
        }

        // The atomic claim-then-insert: the marker is taken and the pushes written as one step, whatever calls it.
        public Task<bool> ClaimAndPushAsync(Guid roomId, long seq, IReadOnlyCollection<PushSpec> pushes, CancellationToken ct)
        {
            Interlocked.Increment(ref PushCalls);
            lock (Markers)
            {
                if (PushFailures > 0) { PushFailures--; throw new InvalidOperationException("db"); }
                if (FailRooms.Contains(roomId)) throw new InvalidOperationException("db");
                if (Markers.RemoveAll(m => m.RoomId == roomId && m.Seq == seq) == 0) return Task.FromResult(false);
                foreach (var p in pushes) if (Outbox.Add(p.Key)) Pushed.Add(p); // ON CONFLICT ("Key") DO NOTHING
                return Task.FromResult(true);
            }
        }

        public Task<bool> ClaimAndPushAsync(PendingPush message, IReadOnlyList<PushSpec> pushes, CancellationToken ct)
            => ClaimAndPushAsync(message.RoomId, message.Seq, pushes, ct);

        public Task SettleAsync(IReadOnlyCollection<(Guid RoomId, long Seq)> messages, CancellationToken ct)
        {
            if (!SettleLost) lock (Markers) Markers.RemoveAll(m => messages.Contains((m.RoomId, m.Seq)));
            return Task.CompletedTask;
        }
    }

    private static SocialChatService.FanRow Row(Guid user, long read, bool push = true)
        => new() { UserId = user, Kind = ChatKinds.Direct, Status = "Active", ReadSeq = read, Push = push };

    private static (PendingPush Marker, Guid Receiver) Add(FakeStore s, Guid room, long seq, DateTime at, long read = 0, bool push = true, DateTime? messageAt = null)
    {
        var him = Guid.NewGuid();
        var sender = Guid.NewGuid();
        var m = new PendingPush { RoomId = room, Seq = seq, MarkerAt = at, SenderId = sender, SenderName = "Asha", MessageAt = messageAt ?? at };
        s.Markers.Add(m);
        s.Fan[(room, seq)] = [Row(sender, seq, false), Row(him, read, push)];
        return (m, him);
    }

    private static string KeyOf(PendingPush m, Guid receiver, long read)
        => SocialPushCopy.DirectMessage(receiver, m.RoomId, m.SenderName, read, m.MessageAt!.Value).Key;

    private static ChatPushSweepJob Job(FakeStore s, Clock c) => new(s, c, NullLogger.Instance);

    private static DateTime Old(int minutes) => Now.AddMinutes(-minutes);

    [Fact]
    public async Task A_pending_marker_is_pushed_and_cleared()
    {
        var s = new FakeStore();
        var (m, him) = Add(s, Guid.NewGuid(), 5, Old(10));

        var pushed = await Job(s, new Clock(Now)).TickAsync(default);

        Assert.Equal(1, pushed);
        Assert.Contains(KeyOf(m, him, 0), s.Outbox);
        Assert.Empty(s.Markers);
    }

    [Fact]
    public async Task A_marker_younger_than_the_grace_is_left_to_the_inline_path()
    {
        var s = new FakeStore();
        Add(s, Guid.NewGuid(), 5, Now.AddSeconds(-30));

        Assert.Equal(0, await Job(s, new Clock(Now)).TickAsync(default));
        Assert.Equal(0, s.PushCalls);
        Assert.Single(s.Markers);
    }

    [Fact]
    public async Task A_message_read_in_full_meanwhile_gets_no_push_and_its_marker_is_cleared()
    {
        var s = new FakeStore();
        Add(s, Guid.NewGuid(), 5, Old(10), read: 5, push: false);

        Assert.Equal(0, await Job(s, new Clock(Now)).TickAsync(default));
        Assert.Equal(0, s.PushCalls);
        Assert.Empty(s.Markers);
    }

    [Fact]
    public async Task A_partial_read_that_leaves_the_message_unread_pushes_once_at_the_current_floor()
    {
        var s = new FakeStore();
        var (m, him) = Add(s, Guid.NewGuid(), 9, Old(10), read: 4);
        var job = Job(s, new Clock(Now));

        Assert.Equal(1, await job.TickAsync(default));
        Assert.Contains(KeyOf(m, him, 4), s.Outbox);
        Assert.Empty(s.Markers);
        Assert.Equal(0, await job.TickAsync(default));
        Assert.Single(s.Outbox);
    }

    [Fact]
    public async Task A_receiver_muted_left_or_blocked_gets_no_push()
    {
        var s = new FakeStore();
        Add(s, Guid.NewGuid(), 5, Old(10), push: false);
        var blocked = Guid.NewGuid();
        Add(s, blocked, 3, Old(7));
        s.Fan[(blocked, 3)][0].Blocked = true;
        s.Fan[(blocked, 3)][1].Blocked = true;
        s.Markers.Add(new PendingPush { RoomId = Guid.NewGuid(), Seq = 1, MarkerAt = Old(6), SenderId = Guid.NewGuid() , MessageAt = Old(6) });

        Assert.Equal(0, await Job(s, new Clock(Now)).TickAsync(default));
        Assert.Equal(0, s.PushCalls);
        Assert.Empty(s.Markers);
    }

    [Fact]
    public async Task A_message_that_is_gone_or_a_system_line_settles_without_a_push()
    {
        var s = new FakeStore();
        s.Markers.Add(new PendingPush { RoomId = Guid.NewGuid(), Seq = 1, MarkerAt = Old(10) });

        Assert.Equal(0, await Job(s, new Clock(Now)).TickAsync(default));
        Assert.Empty(s.FanCalls);
        Assert.Empty(s.Markers);
    }

    [Fact]
    public async Task A_sender_who_left_does_not_suppress_the_receivers_push()
    {
        var s = new FakeStore();
        var (m, him) = Add(s, Guid.NewGuid(), 5, Old(10));
        s.Fan[(m.RoomId, 5)].RemoveAt(0);

        Assert.Equal(1, await Job(s, new Clock(Now)).TickAsync(default));
        Assert.Contains(KeyOf(m, him, 0), s.Outbox);
    }

    [Fact]
    public async Task A_message_older_than_the_push_life_is_not_pushed()
    {
        var s = new FakeStore();
        Add(s, Guid.NewGuid(), 5, Old(10), messageAt: Now - SocialPushCopy.ChatPushLife - TimeSpan.FromMinutes(1));

        Assert.Equal(0, await Job(s, new Clock(Now)).TickAsync(default));
        Assert.Equal(0, s.PushCalls);
        Assert.Empty(s.Markers);
    }

    [Fact]
    public async Task The_push_life_counts_from_the_message_not_from_the_sweep()
    {
        var s = new FakeStore();
        Add(s, Guid.NewGuid(), 5, Old(25), messageAt: Old(25));

        await Job(s, new Clock(Now)).TickAsync(default);

        Assert.Equal(SocialPushCopy.ChatPushLife - TimeSpan.FromMinutes(25), s.Pushed.Single().Expires);
        Assert.True(ChatPushSweepJob.Window < SocialPushCopy.ChatPushLife);
    }

    [Fact]
    public async Task A_marker_past_the_window_is_dropped_unsent_and_counted_as_window_expired()
    {
        var s = new FakeStore();
        Add(s, Guid.NewGuid(), 1, Old(45));
        var (fresh, him) = Add(s, Guid.NewGuid(), 1, Old(10));
        var expired = CountOutcome("window_expired");

        var pushed = await Job(s, new Clock(Now)).TickAsync(default);

        Assert.Equal(1, expired());
        Assert.Equal(1, pushed);
        Assert.Equal(TimeSpan.FromMinutes(30), ChatPushSweepJob.Window);
        Assert.Contains(KeyOf(fresh, him, 0), s.Outbox);
        Assert.Empty(s.Markers);
    }

    [Fact]
    public async Task The_lag_metric_is_the_age_of_the_oldest_marker_and_zero_when_none()
    {
        var s = new FakeStore();
        var lags = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Name == "chat.push.sweep.lag") l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<double>((_, v, _, _) => { lock (lags) lags.Add(v); });
        listener.Start();
        Add(s, Guid.NewGuid(), 1, Old(12));
        Add(s, Guid.NewGuid(), 1, Old(5));
        var job = Job(s, new Clock(Now));

        await job.TickAsync(default);
        await job.TickAsync(default);

        Assert.Equal([TimeSpan.FromMinutes(12).TotalSeconds, 0d], lags);
    }

    [Fact]
    public async Task One_tick_handles_at_most_the_chunk_budget_and_the_next_tick_continues()
    {
        var s = new FakeStore();
        var total = ChatPushSweepJob.ChunkSize * ChatPushSweepJob.MaxChunksPerTick + 100;
        for (var i = 0; i < total; i++) Add(s, Guid.NewGuid(), 1, Now.AddMinutes(-25).AddMilliseconds(i));
        var job = Job(s, new Clock(Now));

        Assert.Equal(1000, await job.TickAsync(default));
        Assert.Equal(1000, s.FanCalls.Count);
        Assert.Equal(100, await job.TickAsync(default));
        Assert.Equal(total, s.FanCalls.Count);
        Assert.Equal(0, await job.TickAsync(default));
        Assert.Empty(s.Markers);
    }

    // ---- failure backoff: persistent failures must not starve newer markers

    private static (List<Guid> Failing, List<(PendingPush Marker, Guid Receiver)> Fresh) Starved(FakeStore s, int failing, int fresh)
    {
        var bad = new List<Guid>();
        for (var i = 0; i < failing; i++)
        {
            var room = Guid.NewGuid();
            bad.Add(room);
            s.FailRooms.Add(room);
            Add(s, room, 1, Now.AddMinutes(-25).AddMilliseconds(i));
        }
        var good = new List<(PendingPush, Guid)>();
        for (var i = 0; i < fresh; i++) good.Add(Add(s, Guid.NewGuid(), 1, Now.AddMinutes(-5).AddMilliseconds(i)));
        return (bad, good);
    }

    [Fact]
    public async Task Fifteen_hundred_failing_markers_do_not_starve_ten_newer_ones()
    {
        var s = new FakeStore();
        var (_, fresh) = Starved(s, 1500, 10);
        var job = Job(s, new Clock(Now));

        await job.TickAsync(default);
        await job.TickAsync(default);

        foreach (var (m, him) in fresh) Assert.Contains(KeyOf(m, him, 0), s.Outbox);
        Assert.Equal(1500, s.Markers.Count);
    }

    [Fact]
    public async Task A_backed_off_marker_is_retried_later_and_pushed_once_it_works_again()
    {
        var s = new FakeStore();
        var (bad, fresh) = Starved(s, 1500, 10);
        var skipped = CountOutcome("backoff_skipped");
        var job = Job(s, new Clock(Now));

        await job.TickAsync(default);
        await job.TickAsync(default);
        Assert.True(skipped() > 0);
        s.FailRooms.Clear();
        for (var i = 0; i < 6 && s.Markers.Count > 0; i++) await job.TickAsync(default);

        Assert.Empty(s.Markers);
        Assert.Equal(1510, s.Outbox.Count);
        Assert.Equal(1500, bad.Count);
        Assert.Equal(10, fresh.Count);
    }

    [Fact]
    public async Task With_spare_capacity_a_failing_marker_is_still_retried_every_tick_and_a_success_clears_its_hint()
    {
        var s = new FakeStore();
        Starved(s, 3, 0);
        var job = Job(s, new Clock(Now));

        await job.TickAsync(default);
        var after = s.PushCalls;
        await job.TickAsync(default);
        Assert.Equal(after * 2, s.PushCalls);
        Assert.Equal(3, job.BackoffHints);

        s.FailRooms.Clear();
        await job.TickAsync(default);

        Assert.Empty(s.Markers);
        Assert.Equal(0, job.BackoffHints);
    }

    [Fact]
    public async Task The_failure_hint_map_is_bounded()
    {
        var s = new FakeStore();
        Starved(s, 300, 0);
        var job = new ChatPushSweepJob(s, new Clock(Now), NullLogger.Instance, maxHints: 50);

        for (var i = 0; i < 6; i++)
        {
            await job.TickAsync(default);
            Assert.True(job.BackoffHints <= 50);
        }

        Assert.Equal(50, job.BackoffHints);
        Assert.Equal(300, s.Markers.Count);
    }

    [Fact]
    public async Task Hints_of_markers_that_vanished_are_dropped()
    {
        var s = new FakeStore();
        Starved(s, 5, 0);
        var job = Job(s, new Clock(Now));
        await job.TickAsync(default);
        Assert.Equal(5, job.BackoffHints);

        s.Markers.Clear();
        for (var i = 0; i < 40; i++) await job.TickAsync(default);

        Assert.Equal(0, job.BackoffHints);
    }

    [Fact]
    public async Task Without_the_lock_nothing_is_read_or_written()
    {
        var s = new FakeStore { Locked = false };
        Add(s, Guid.NewGuid(), 5, Old(10));

        Assert.Equal(0, await Job(s, new Clock(Now)).TickAsync(default));
        Assert.Equal(0, s.PendingCalls);
        Assert.Equal(0, s.ExpireCalls);
        Assert.Equal(0, s.PushCalls);
        Assert.Single(s.Markers);
    }

    [Fact]
    public async Task The_lock_is_released_after_the_tick()
    {
        var s = new FakeStore();
        await Job(s, new Clock(Now)).TickAsync(default);
        Assert.True(s.Gate.Disposed);
    }

    [Fact]
    public async Task A_throwing_insert_keeps_the_marker_counts_the_try_and_the_next_tick_retries_it()
    {
        var s = new FakeStore { PushFailures = 1 };
        var (m, him) = Add(s, Guid.NewGuid(), 5, Old(10));
        var job = Job(s, new Clock(Now));

        Assert.Equal(0, await job.TickAsync(default));
        Assert.Empty(s.Outbox);
        Assert.Single(s.Markers);
        Assert.Equal(1, await job.TickAsync(default));
        Assert.Contains(KeyOf(m, him, 0), s.Outbox);
        Assert.Empty(s.Markers);
    }

    [Fact]
    public async Task A_failing_pending_read_is_survived_and_retried()
    {
        var s = new FakeStore { PendingFailures = 1 };
        var (m, him) = Add(s, Guid.NewGuid(), 5, Old(10));
        var job = Job(s, new Clock(Now));

        Assert.Equal(0, await job.TickAsync(default));
        Assert.Equal(1, await job.TickAsync(default));
        Assert.Contains(KeyOf(m, him, 0), s.Outbox);
        Assert.True(s.Gate.Disposed);
    }

    [Fact]
    public async Task An_outage_longer_than_the_old_attempt_limit_keeps_every_marker_until_the_window()
    {
        var s = new FakeStore { PushFailures = 50 };
        var (m, him) = Add(s, Guid.NewGuid(), 5, Old(20));
        var job = Job(s, new Clock(Now));

        for (var i = 0; i < 10; i++) Assert.Equal(0, await job.TickAsync(default));
        Assert.Single(s.Markers);
        Assert.Empty(s.Outbox);

        s.PushFailures = 0;
        Assert.Equal(1, await job.TickAsync(default));
        Assert.Contains(KeyOf(m, him, 0), s.Outbox);
        Assert.Empty(s.Markers);
    }

    [Fact]
    public async Task Failure_logs_are_bounded_per_tick()
    {
        var s = new FakeStore { PushFailures = 1000 };
        for (var i = 0; i < 40; i++) Add(s, Guid.NewGuid(), 1, Old(20));
        var log = new CountingLogger();

        await new ChatPushSweepJob(s, new Clock(Now), log).TickAsync(default);

        Assert.Equal(ChatPushSweepJob.MaxFailureLogsPerTick, log.Warnings);
        Assert.Equal(40, s.Markers.Count);
    }

    private sealed class CountingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public int Warnings;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) Interlocked.Increment(ref Warnings);
        }
    }

    [Fact]
    public async Task A_marker_that_is_not_claimed_writes_no_push()
    {
        var s = new FakeStore();
        var (m, _) = Add(s, Guid.NewGuid(), 5, Old(10));
        s.Markers.Clear(); // taken by someone else after the pending read: simulated by a store that serves the stale marker
        var stale = new StaleReadStore(s, m);

        Assert.Equal(0, await new ChatPushSweepJob(stale, new Clock(Now), NullLogger.Instance).TickAsync(default));
        Assert.Empty(s.Outbox);
    }

    private sealed class StaleReadStore(FakeStore inner, PendingPush marker) : IChatPushSweepStore
    {
        public Task<IAsyncDisposable?> TryLockAsync(CancellationToken ct) => inner.TryLockAsync(ct);
        public Task<int> ExpireAsync(DateTime o, CancellationToken ct) => inner.ExpireAsync(o, ct);
        public Task<IReadOnlyList<PendingPush>> PendingAsync(PendingCursor a, DateTime t, int l, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<PendingPush>>(Cmp(a) ? [marker] : []);
        private bool Cmp(PendingCursor a) => a.At < marker.MarkerAt;
        public Task<IReadOnlyList<SocialChatService.FanRow>> FanAsync(PendingPush m, CancellationToken ct) => inner.FanAsync(m, ct);
        public Task<bool> ClaimAndPushAsync(PendingPush m, IReadOnlyList<PushSpec> p, CancellationToken ct) => inner.ClaimAndPushAsync(m, p, ct);
        public Task SettleAsync(IReadOnlyCollection<(Guid RoomId, long Seq)> m, CancellationToken ct) => inner.SettleAsync(m, ct);
    }

    [Fact]
    public async Task A_lost_marker_delete_after_a_push_cannot_cause_a_second_push()
    {
        var s = new FakeStore();
        var (m, him) = Add(s, Guid.NewGuid(), 5, Old(10));
        var pushes = SocialChatService.PlanFanOut(s.Fan[(m.RoomId, 5)], m.SenderId!.Value, m.RoomId,
            new ChatMessageDto { Seq = 5, CreatedAt = m.MessageAt!.Value }, "Asha", withEvents: false).Pushes;

        Assert.True(await s.ClaimAndPushAsync(m.RoomId, 5, pushes, default)); // the inline push claimed the marker in its statement
        s.Fan[(m.RoomId, 5)][1].ReadSeq = 2; // the floor moved afterwards: a different push key than the first one

        Assert.Equal(0, await Job(s, new Clock(Now)).TickAsync(default));
        Assert.Single(s.Outbox);
        Assert.Contains(KeyOf(m, him, 0), s.Outbox);
    }

    [Fact]
    public async Task Inline_and_sweep_racing_on_one_message_write_exactly_one_push()
    {
        for (var round = 0; round < 50; round++)
        {
            var s = new FakeStore();
            var (m, _) = Add(s, Guid.NewGuid(), 5, Old(10));
            var rows = s.Fan[(m.RoomId, 5)];
            var pushes = SocialChatService.PlanFanOut(rows, m.SenderId!.Value, m.RoomId,
                new ChatMessageDto { Seq = 5, CreatedAt = m.MessageAt!.Value }, "Asha", withEvents: false).Pushes;
            var job = Job(s, new Clock(Now));

            await Task.WhenAll(Task.Run(() => s.ClaimAndPushAsync(m.RoomId, 5, pushes, default)), Task.Run(() => job.TickAsync(default)));

            Assert.Single(s.Outbox);
            Assert.Empty(s.Markers);
        }
    }

    private static Func<long> CountOutcome(string outcome)
    {
        long n = 0;
        var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Name == "chat.push.sweep") l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((_, v, tags, _) =>
        {
            foreach (var t in tags) if (t.Key == "outcome" && (string?)t.Value == outcome) Interlocked.Add(ref n, v);
        });
        listener.Start();
        return () => Interlocked.Read(ref n);
    }

    // ---- the send path: when the pending marker is released

    private sealed class FakeMarkers : IChatPushMarkers
    {
        public readonly List<(Guid Room, long Seq)> Cleared = [];
        public int Failures;
        public Task ClearAsync(IReadOnlyCollection<(Guid RoomId, long Seq)> messages)
        {
            if (Failures > 0) { Failures--; throw new InvalidOperationException("db"); }
            Cleared.AddRange(messages);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeClaim : IChatPushClaim
    {
        public int Calls, Failures, Written;
        public bool Claimable = true;
        public Task<bool> ClaimAndPushAsync(Guid roomId, long seq, IReadOnlyCollection<PushSpec> pushes, CancellationToken ct)
        {
            Calls++;
            if (Failures > 0) { Failures--; throw new InvalidOperationException("db"); }
            if (!Claimable) return Task.FromResult(false);
            Claimable = false;
            Written += pushes.Count;
            return Task.FromResult(true);
        }
    }

    private sealed class NoRealtime : ISocialRealtime
    {
        public Task SendAsync(IReadOnlyCollection<SocialHubEvent> events) => Task.CompletedTask;
    }

    private static (SocialChatService Service, SocialAfterCommit After, FakeMarkers Markers, FakeClaim Claim) Send(int pushFailures)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite()).Options);
        var markers = new FakeMarkers();
        var claim = new FakeClaim { Failures = pushFailures };
        var after = new SocialAfterCommit(db, new NoRealtime(), new RecordingLiveHints(), new RecordingNoticeWriter(), null, null, markers);
        var service = new SocialChatService(db, null!, after, TimeProvider.System, NullLogger<SocialChatService>.Instance, null!, null!, null!, claim);
        return (service, after, markers, claim);
    }

    private static SocialChatService.FanOutPlan PlanWithPush(Guid room)
    {
        var me = Guid.NewGuid();
        var him = Guid.NewGuid();
        return SocialChatService.PlanFanOut([Row(me, 7, false), Row(him, 0)], me, room,
            new ChatMessageDto { Seq = 7, CreatedAt = Now }, "Asha", withEvents: false);
    }

    [Fact]
    public async Task A_push_is_written_by_the_claim_and_the_flush_deletes_nothing()
    {
        var (service, after, markers, claim) = Send(0);
        var room = Guid.NewGuid();

        Assert.True(await service.DeliverAsync(PlanWithPush(room), room, 7));
        await after.FlushAsync();

        Assert.Equal(1, claim.Calls);
        Assert.Equal(1, claim.Written);
        Assert.Empty(markers.Cleared);
    }

    [Fact]
    public async Task A_marker_already_taken_writes_no_push_and_is_not_a_failure()
    {
        var (service, after, markers, claim) = Send(0);
        claim.Claimable = false;
        var room = Guid.NewGuid();

        Assert.True(await service.DeliverAsync(PlanWithPush(room), room, 7));
        await after.FlushAsync();

        Assert.Equal(0, claim.Written);
        Assert.Empty(markers.Cleared);
    }

    [Fact]
    public async Task A_message_with_nothing_to_push_releases_the_marker_in_the_flush()
    {
        var (service, after, markers, claim) = Send(0);
        var room = Guid.NewGuid();
        var me = Guid.NewGuid();
        var plan = SocialChatService.PlanFanOut([Row(me, 7, false), Row(Guid.NewGuid(), 7, false)], me, room,
            new ChatMessageDto { Seq = 7, CreatedAt = Now }, "Asha", withEvents: false);

        Assert.True(await service.DeliverAsync(plan, room, 7));
        await after.FlushAsync();

        Assert.Equal(0, claim.Calls);
        Assert.Equal([(room, 7L)], markers.Cleared);
    }

    [Fact]
    public async Task A_sender_who_left_right_after_sending_still_pushes_to_the_receivers()
    {
        var (service, after, markers, claim) = Send(0);
        var room = Guid.NewGuid();
        var sender = Guid.NewGuid();
        var plan = SocialChatService.PlanFanOut([Row(Guid.NewGuid(), 0)], sender, room,
            new ChatMessageDto { Seq = 7, CreatedAt = Now }, "Asha", withEvents: false);

        Assert.True(await service.DeliverAsync(plan, room, 7));
        await after.FlushAsync();

        Assert.Equal(1, claim.Written);
        Assert.Empty(markers.Cleared);
    }

    [Fact]
    public async Task A_push_that_throws_twice_leaves_the_marker_untouched_for_the_sweep()
    {
        var (service, after, markers, claim) = Send(2);
        var room = Guid.NewGuid();

        Assert.False(await service.DeliverAsync(PlanWithPush(room), room, 7));
        await after.FlushAsync();

        Assert.Equal(2, claim.Calls);
        Assert.Equal(0, claim.Written);
        Assert.Empty(markers.Cleared);
    }

    [Fact]
    public async Task A_push_that_works_on_the_immediate_retry_is_written_once()
    {
        var (service, _, _, claim) = Send(1);
        var room = Guid.NewGuid();

        Assert.True(await service.DeliverAsync(PlanWithPush(room), room, 7));

        Assert.Equal(2, claim.Calls);
        Assert.Equal(1, claim.Written);
    }

    [Fact]
    public async Task A_failed_nothing_to_push_delete_is_kept_for_the_next_flush_and_never_throws()
    {
        var (service, after, markers, _) = Send(0);
        markers.Failures = 1;
        var room = Guid.NewGuid();
        var me = Guid.NewGuid();
        await service.DeliverAsync(SocialChatService.PlanFanOut([Row(me, 7, false)], me, room,
            new ChatMessageDto { Seq = 7, CreatedAt = Now }, "Asha", withEvents: false), room, 7);

        await after.FlushAsync();
        Assert.Empty(markers.Cleared);
        await after.FlushAsync();
        Assert.Single(markers.Cleared);
    }

    [Fact]
    public async Task A_unit_that_starts_again_releases_nothing()
    {
        var (service, after, markers, _) = Send(0);
        var room = Guid.NewGuid();
        var me = Guid.NewGuid();
        await service.DeliverAsync(SocialChatService.PlanFanOut([Row(me, 7, false)], me, room,
            new ChatMessageDto { Seq = 7, CreatedAt = Now }, "Asha", withEvents: false), room, 7);

        after.Clear();
        await after.FlushAsync();

        Assert.Empty(markers.Cleared);
    }

    [Fact]
    public void The_message_insert_writes_the_marker_in_the_same_statement_and_only_for_a_new_row()
    {
        var sql = System.Text.RegularExpressions.Regex.Replace(SocialChatService.InsertMessageSql, @"\s+", " ");
        Assert.Contains("INSERT INTO \"ChatPushPending\" (\"RoomId\", \"Seq\") SELECT @room, @seq FROM ins WHERE @pending ON CONFLICT (\"RoomId\", \"Seq\") DO NOTHING", sql);
        Assert.EndsWith("SELECT \"CreatedAt\", \"ExpiresAt\" FROM ins", sql);
    }
}
