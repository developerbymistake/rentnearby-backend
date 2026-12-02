using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Social;
using StackExchange.Redis;

namespace RentNearBy.Tests.Social.Chat;

// Owner 2026-12-02: a Free traveller sends ONE Direct text per IST calendar day over all Direct rooms; Plus and the plan /
// event group rooms are outside the rule. The counter is one Redis set per sender per day.
public class DirectTextDayRuleTests
{
    [Fact]
    public void The_two_free_limits_are_one_each()
    {
        Assert.Equal(1, SocialLimits.FreeDirectTextsPerDay);
        Assert.Equal(1, SocialLimits.FreeMessagesPerRoom);
    }

    [Fact]
    public void The_day_turns_at_midnight_ist_not_utc()
    {
        var lastSecond = new DateTime(2026, 12, 2, 18, 29, 59, DateTimeKind.Utc);   // 23:59:59 IST of 2 Dec
        var midnight = new DateTime(2026, 12, 2, 18, 30, 0, DateTimeKind.Utc);      // 00:00:00 IST of 3 Dec
        Assert.Equal(new DateOnly(2026, 12, 2), DirectTextDay.Of(lastSecond));
        Assert.Equal(new DateOnly(2026, 12, 3), DirectTextDay.Of(midnight));
        Assert.Equal(new DateOnly(2026, 12, 3), DirectTextDay.Of(new DateTime(2026, 12, 2, 23, 59, 59, DateTimeKind.Utc)));
        Assert.Equal(midnight, DirectTextDay.ResetsAtUtc(new DateOnly(2026, 12, 2)));
        Assert.Equal(midnight, DirectTextDay.StartUtc(new DateOnly(2026, 12, 3)));
        Assert.Equal(DateTimeKind.Utc, DirectTextDay.ResetsAtUtc(new DateOnly(2026, 12, 2)).Kind);
    }

    [Fact]
    public void One_key_per_user_per_ist_day()
    {
        var user = Guid.Parse("11111111-2222-4333-8444-555555555555");
        Assert.Equal("dmfree:11111111222243338444555555555555:20261202", DirectTextDay.Key(user, new DateOnly(2026, 12, 2)));
        Assert.NotEqual(DirectTextDay.Key(user, new DateOnly(2026, 12, 2)), DirectTextDay.Key(user, new DateOnly(2026, 12, 3)));
        Assert.NotEqual(DirectTextDay.Key(user, new DateOnly(2026, 12, 2)), DirectTextDay.Key(Guid.NewGuid(), new DateOnly(2026, 12, 2)));
    }

    private static string Direct(string status, bool iStarted, long lastSeq, bool isPlus, bool spent, bool? directFree = null, int sentCount = 0)
        => SocialChatService.LockOf(ChatKinds.Direct, status, iStarted, lastSeq, false, isPlus, true, sentCount, directFree, directSpent: spent);

    [Fact]
    public void A_free_sender_is_locked_in_every_direct_room_once_the_day_text_is_used()
    {
        Assert.Equal(ChatLocks.None, Direct(ChatRoomStatuses.Active, false, 0, false, spent: false));
        Assert.Equal(ChatLocks.None, Direct(ChatRoomStatuses.Active, true, 9, false, spent: false, sentCount: 9));   // the room's own count never locks
        Assert.Equal(ChatLocks.Plus, Direct(ChatRoomStatuses.Active, false, 0, false, spent: true));                 // a room he never wrote in
        Assert.Equal(ChatLocks.Plus, Direct(ChatRoomStatuses.Active, true, 3, false, spent: true));
        Assert.Equal(ChatLocks.Plus, Direct(ChatRoomStatuses.Request, false, 1, false, spent: true));                // a request he received
    }

    [Fact]
    public void Plus_and_payment_off_never_see_the_day_lock()
    {
        Assert.Equal(ChatLocks.None, Direct(ChatRoomStatuses.Active, true, 3, true, spent: true));
        Assert.Equal(ChatLocks.None, Direct(ChatRoomStatuses.Active, true, 3, false, spent: true, directFree: true));
    }

    [Fact]
    public void Request_rules_are_unchanged()
    {
        // A Free starter waits on his request behind the Plus lock on any day; Plus keeps sending; nobody learns of a decline.
        Assert.Equal(ChatLocks.Plus, Direct(ChatRoomStatuses.Request, true, 1, false, spent: false));
        Assert.Equal(ChatLocks.Plus, Direct(ChatRoomStatuses.Declined, true, 1, false, spent: false));
        Assert.Equal(ChatLocks.None, Direct(ChatRoomStatuses.Request, true, 1, true, spent: false));
        Assert.Equal(ChatLocks.AwaitingReply, Direct(ChatRoomStatuses.Declined, true, 1, true, spent: false));
        // Plus cannot be bought: the starter waits for the reply.
        Assert.Equal(ChatLocks.AwaitingReply, Direct(ChatRoomStatuses.Request, true, 1, false, spent: false, directFree: true));
        Assert.Equal(ChatLocks.Left, Direct(ChatRoomStatuses.Declined, false, 1, false, spent: false));
        Assert.Equal(ChatLocks.None, Direct(ChatRoomStatuses.Request, true, 0, false, spent: false));   // nothing sent yet
    }

    [Fact]
    public void Group_rooms_ignore_the_day_text()
    {
        string Trip(bool groupChat, int sentCount, bool spent)
            => SocialChatService.LockOf(ChatKinds.Trip, ChatRoomStatuses.Active, false, 5, false, false, groupChat, sentCount, directSpent: spent);
        Assert.Equal(ChatLocks.None, Trip(groupChat: false, sentCount: 0, spent: true));
        Assert.Equal(ChatLocks.Plus, Trip(groupChat: false, sentCount: 1, spent: false));
        Assert.Equal(ChatLocks.None, Trip(groupChat: true, sentCount: 9, spent: true));
    }

    [Fact]
    public void Room_dto_carries_the_day_lock()
    {
        var me = Guid.NewGuid();
        var row = new SocialChatService.RoomRow { RoomId = Guid.NewGuid(), Kind = ChatKinds.Direct, Status = ChatRoomStatuses.Active, PeerId = Guid.NewGuid() };
        var open = SocialChatService.ToRoom(row, me, isPlus: false, directFree: false, directSpent: false);
        Assert.Equal((ChatLocks.None, true), (open.Lock, open.CanSend));
        var spent = SocialChatService.ToRoom(row, me, isPlus: false, directFree: false, directSpent: true);
        Assert.Equal((ChatLocks.Plus, false), (spent.Lock, spent.CanSend));
        var plus = SocialChatService.ToRoom(row, me, isPlus: true, directFree: true, directSpent: true);
        Assert.Equal((ChatLocks.None, true), (plus.Lock, plus.CanSend));
    }

    private static string Src(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }

    // The slot is taken before the transaction (no network call inside it), settled after it, and a replay never takes one.
    [Fact]
    public void Send_takes_the_slot_outside_the_transaction_and_settles_it()
    {
        var service = Src("RentNearBy.Infrastructure", "Services", "Social", "SocialChatService.cs");
        var core = service[service.IndexOf("private async Task<BuddyResult<ChatMessageDto>> SendCoreAsync(", StringComparison.Ordinal)..];
        core = core[..core.IndexOf("private const string ReplayMarker", StringComparison.Ordinal)];
        var replay = core.IndexOf("ReplayAsync(me, roomId, clientMessageId, ct)", StringComparison.Ordinal);
        var take = core.IndexOf("TakeDirectAsync(me, clientMessageId, limits, ct)", StringComparison.Ordinal);
        var tx = core.IndexOf("BeginTransactionAsync", StringComparison.Ordinal);
        var settle = core.LastIndexOf("SettleDirectAsync(me, clientMessageId, slot, stored: result.Ok || result.ErrorType == ReplayMarker)", StringComparison.Ordinal);
        Assert.True(replay >= 0 && replay < take && take < tx && tx < settle, $"{replay} {take} {tx} {settle}");
        Assert.Contains("pre.Kind == ChatKinds.Direct ? await TakeDirectAsync", core);
        Assert.Contains("SettleDirectAsync(me, clientMessageId, slot, stored: false);", core);

        var start = service[service.IndexOf("public async Task<BuddyResult<StartedChatDto>> StartAsync(", StringComparison.Ordinal)..];
        start = start[..start.IndexOf("private const string ChargedSql", StringComparison.Ordinal)];
        Assert.True(start.IndexOf("TakeDirectAsync(", StringComparison.Ordinal) < start.IndexOf("StartInTxAsync(me, him", StringComparison.Ordinal));
        Assert.Contains("SettleDirectAsync(me, clientMessageId, slot, stored: outcome.Error is { Ok: true })", start);
        Assert.Contains("DirectFree(limits) ? null : await directQuota.TakeAsync", service);
        Assert.Contains("!DirectFree(limits) && await directQuota.SpentAsync", service);
    }

    [Fact]
    public void The_quota_is_registered_and_its_script_is_atomic_and_expires()
    {
        Assert.Contains("AddScoped<IDirectTextQuota, DirectTextQuota>()", Src("RentNearBy.Api", "Extensions", "OutingSocialExtensions.cs"));
        foreach (var command in new[] { "'SISMEMBER'", "'SCARD'", "'SADD'", "'EXPIREAT'" })
            Assert.Contains(command, DirectTextQuota.TakeScript);
        Assert.Contains("mm.\"UserId\" = @me", DirectTextQuota.SpentTodaySql);
        Assert.Contains("r.\"Kind\" = 'D'", DirectTextQuota.SpentTodaySql);
        Assert.Contains("m.\"CreatedAt\" >= @since", DirectTextQuota.SpentTodaySql);
    }

    // G17: a slot the store granted is confirmed in the database under the sender lock (a text stored while the store was
    // down has no member), the store is repaired outside the transaction, and the repair reads at most the day's limit.
    [Fact]
    public void A_granted_slot_is_confirmed_in_the_database_and_the_store_is_repaired_after_the_transaction()
    {
        var service = Src("RentNearBy.Infrastructure", "Services", "Social", "SocialChatService.cs");
        Assert.Equal(2, service.Split("slot is { State: DirectTextTake.Unknown or DirectTextTake.Taken } open").Length - 1);
        Assert.DoesNotContain("slot is { State: DirectTextTake.Unknown } unknown", service);
        Assert.Contains("stored && s.State is DirectTextTake.Held or DirectTextTake.Unknown) await directQuota.TakeAsync(me, clientMessageId)", service);

        var core = service[service.IndexOf("private async Task<BuddyResult<ChatMessageDto>> SendCoreAsync(", StringComparison.Ordinal)..];
        core = core[..core.IndexOf("private const string ReplayMarker", StringComparison.Ordinal)];
        Assert.True(core.IndexOf("await tx.CommitAsync(c)", StringComparison.Ordinal) < core.IndexOf("RestoreDirectAsync(me, slot, result, ct)", StringComparison.Ordinal));
        var start = service[service.IndexOf("public async Task<BuddyResult<StartedChatDto>> StartAsync(", StringComparison.Ordinal)..];
        start = start[..start.IndexOf("private Task<(Guid? Room, BuddyResult<ChatMessageDto>? Error)> StartInTxAsync(", StringComparison.Ordinal)];
        Assert.Contains("RestoreDirectAsync(me, slot, outcome.Error, ct)", start);

        Assert.Contains("'SADD'", DirectTextQuota.RestoreScript);
        Assert.Contains("'EXPIREAT'", DirectTextQuota.RestoreScript);
        Assert.Contains("LIMIT " + SocialLimits.FreeDirectTextsPerDay, DirectTextQuota.StoredTodaySql);
        Assert.Contains("mm.\"UserId\" = @me", DirectTextQuota.StoredTodaySql);
        Assert.Contains("m.\"CreatedAt\" >= @since", DirectTextQuota.StoredTodaySql);
        Assert.DoesNotContain("@client", DirectTextQuota.StoredTodaySql);
    }
}

// The counter itself: the same scenarios on the in-memory model (always) and on a real Redis (REDIS_TEST_URL).
public class DirectTextQuotaCounterTests
{
    private static readonly DateTime Noon = DateTime.SpecifyKind(DirectTextDay.StartUtc(DirectTextDay.Of(DateTime.UtcNow)).AddHours(12), DateTimeKind.Utc);

    private static DirectTextQuota Quota(IConnectionMultiplexer redis, TimeProvider clock) => new(null!, new RedisGuarded(redis, clock), clock);

    private static async Task TakeHoldSpendReleaseAsync(IConnectionMultiplexer redis, TimeProvider clock)
    {
        var quota = Quota(redis, clock);
        var user = Guid.NewGuid();
        var first = Guid.NewGuid();
        Assert.False(await quota.SpentAsync(user));
        var taken = await quota.TakeAsync(user, first);
        Assert.Equal(DirectTextTake.Taken, taken.State);
        Assert.Equal(DirectTextDay.Of(clock.GetUtcNow().UtcDateTime), taken.Day);
        Assert.Equal(quota.ResetsAtUtc(), taken.ResetsAtUtc);
        Assert.True(await quota.SpentAsync(user));
        Assert.Equal(DirectTextTake.Held, (await quota.TakeAsync(user, first)).State);        // a retry of the same message
        Assert.Equal(DirectTextTake.Held, (await quota.TakeAsync(user, first)).State);
        Assert.Equal(DirectTextTake.Spent, (await quota.TakeAsync(user, Guid.NewGuid())).State);
        Assert.Equal(DirectTextTake.Taken, (await quota.TakeAsync(Guid.NewGuid(), first)).State);   // another user is another key

        await quota.ReleaseAsync(user, Guid.NewGuid(), taken.Day);                            // a stranger id releases nothing
        Assert.True(await quota.SpentAsync(user));
        await quota.ReleaseAsync(user, first, taken.Day);
        Assert.False(await quota.SpentAsync(user));
        Assert.Equal(DirectTextTake.Taken, (await quota.TakeAsync(user, Guid.NewGuid())).State);
    }

    private static async Task ParallelTakesAsync(IConnectionMultiplexer redis, TimeProvider clock)
    {
        var quota = Quota(redis, clock);
        var user = Guid.NewGuid();
        var different = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() => quota.TakeAsync(user, Guid.NewGuid()))));
        Assert.Equal(1, different.Count(s => s.State == DirectTextTake.Taken));
        Assert.Equal(39, different.Count(s => s.State == DirectTextTake.Spent));

        var twinUser = Guid.NewGuid();
        var twin = Guid.NewGuid();
        var same = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() => quota.TakeAsync(twinUser, twin))));
        Assert.Equal(1, same.Count(s => s.State == DirectTextTake.Taken));
        Assert.Equal(39, same.Count(s => s.State == DirectTextTake.Held));
    }

    private static async Task MidnightAsync(IConnectionMultiplexer redis, MovingClock clock)
    {
        var quota = Quota(redis, clock);
        var user = Guid.NewGuid();
        var today = DirectTextDay.Of(clock.GetUtcNow().UtcDateTime);
        clock.Set(DirectTextDay.ResetsAtUtc(today).AddSeconds(-1));                           // 23:59:59 IST
        var late = await quota.TakeAsync(user, Guid.NewGuid());
        Assert.Equal((DirectTextTake.Taken, today), (late.State, late.Day));
        Assert.True(await quota.SpentAsync(user));
        clock.Set(DirectTextDay.ResetsAtUtc(today));                                          // 00:00:00 IST
        Assert.False(await quota.SpentAsync(user));
        var early = await quota.TakeAsync(user, Guid.NewGuid());
        Assert.Equal((DirectTextTake.Taken, today.AddDays(1)), (early.State, early.Day));
        Assert.Equal(DirectTextTake.Spent, (await quota.TakeAsync(user, Guid.NewGuid())).State);
    }

    // G17: the write back of a text stored while the store was down. Twice = once; the key still ends at midnight IST.
    private static async Task WriteBackAsync(IConnectionMultiplexer redis, TimeProvider clock)
    {
        var quota = Quota(redis, clock);
        var user = Guid.NewGuid();
        var stored = Guid.NewGuid();
        var day = DirectTextDay.Of(clock.GetUtcNow().UtcDateTime);
        await quota.WriteBackAsync(user, day, []);
        Assert.False(await quota.SpentAsync(user));

        await quota.WriteBackAsync(user, day, [stored]);
        Assert.True(await quota.SpentAsync(user));
        Assert.Equal(DirectTextTake.Held, (await quota.TakeAsync(user, stored)).State);       // a retry of the stored message
        Assert.Equal(DirectTextTake.Spent, (await quota.TakeAsync(user, Guid.NewGuid())).State);

        await quota.WriteBackAsync(user, day, [stored]);
        await quota.ReleaseAsync(user, stored, day);                                          // one member, not two
        Assert.False(await quota.SpentAsync(user));
    }

    [Fact]
    public Task A_stored_text_is_written_back_once() => WriteBackAsync(new DirectTextRedis(new MovingClock(Noon)).Connection, new MovingClock(Noon));

    [RedisFact]
    public Task Redis_a_stored_text_is_written_back_once() => WriteBackAsync(RedisTestServer.Connection, new MovingClock(Noon));

    [Fact]
    public async Task The_write_back_key_ends_at_the_next_midnight_ist_and_a_stopped_redis_never_throws()
    {
        var clock = new MovingClock(Noon);
        var redis = new DirectTextRedis(clock);
        var user = Guid.NewGuid();
        var day = DirectTextDay.Of(clock.GetUtcNow().UtcDateTime);
        await Quota(redis.Connection, clock).WriteBackAsync(user, day, [Guid.NewGuid()]);
        Assert.Equal(new DateTimeOffset(DirectTextDay.ResetsAtUtc(day)).ToUnixTimeSeconds(), redis.Sets[DirectTextDay.Key(user, day)].ExpireAtUnix);
        Assert.Equal(["ScriptEvaluateAsync"], redis.Log);
        clock.Set(DirectTextDay.ResetsAtUtc(day));
        Assert.Equal(0, redis.Used(DirectTextDay.Key(user, day)));

        redis.Down();
        var down = Quota(redis.Connection, clock);
        await down.WriteBackAsync(user, day, [Guid.NewGuid()]);
        await down.RestoreAsync(user, TestContext.Current.CancellationToken);                 // breaker open: no database read
        await new DirectTextQuota(null!, new RedisGuarded(null, clock), clock).RestoreAsync(user, TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task Take_hold_spend_release() => TakeHoldSpendReleaseAsync(new DirectTextRedis(new MovingClock(Noon)).Connection, new MovingClock(Noon));

    [Fact]
    public Task Forty_parallel_takes_give_one_slot() => ParallelTakesAsync(new DirectTextRedis(new MovingClock(Noon)).Connection, new MovingClock(Noon));

    [Fact]
    public Task The_text_comes_back_at_midnight_ist()
    {
        var clock = new MovingClock(Noon);
        return MidnightAsync(new DirectTextRedis(clock).Connection, clock);
    }

    [Fact]
    public async Task The_key_ends_at_the_next_midnight_ist()
    {
        var clock = new MovingClock(Noon);
        var redis = new DirectTextRedis(clock);
        var user = Guid.NewGuid();
        var slot = await Quota(redis.Connection, clock).TakeAsync(user, Guid.NewGuid(), TestContext.Current.CancellationToken);
        var stored = redis.Sets[DirectTextDay.Key(user, slot.Day)];
        Assert.Equal(new DateTimeOffset(DirectTextDay.ResetsAtUtc(slot.Day)).ToUnixTimeSeconds(), stored.ExpireAtUnix);
        clock.Set(DirectTextDay.ResetsAtUtc(slot.Day));
        Assert.Equal(0, redis.Used(DirectTextDay.Key(user, slot.Day)));
    }

    [Fact]
    public async Task Lock_state_is_one_command_and_a_send_is_one_script()
    {
        var clock = new MovingClock(Noon);
        var redis = new DirectTextRedis(clock);
        var quota = Quota(redis.Connection, clock);
        var user = Guid.NewGuid();
        await quota.SpentAsync(user, TestContext.Current.CancellationToken);
        Assert.Equal(["SetLengthAsync"], redis.Log);
        redis.Log.Clear();
        await quota.TakeAsync(user, Guid.NewGuid(), TestContext.Current.CancellationToken);
        Assert.Equal(["ScriptEvaluateAsync"], redis.Log);
    }

    [Fact]
    public async Task A_stopped_redis_answers_unknown_and_never_throws()
    {
        var clock = new MovingClock(Noon);
        var redis = new DirectTextRedis(clock);
        redis.Down();
        var quota = Quota(redis.Connection, clock);
        var slot = await quota.TakeAsync(Guid.NewGuid(), Guid.NewGuid(), TestContext.Current.CancellationToken);
        Assert.Equal(DirectTextTake.Unknown, slot.State);
        await quota.ReleaseAsync(Guid.NewGuid(), Guid.NewGuid(), slot.Day);

        var none = new DirectTextQuota(null!, new RedisGuarded(null, clock), clock);
        Assert.Equal(DirectTextTake.Unknown, (await none.TakeAsync(Guid.NewGuid(), Guid.NewGuid(), TestContext.Current.CancellationToken)).State);
    }

    [RedisFact]
    public Task Redis_take_hold_spend_release() => TakeHoldSpendReleaseAsync(RedisTestServer.Connection, new MovingClock(Noon));

    [RedisFact]
    public Task Redis_forty_parallel_takes_give_one_slot() => ParallelTakesAsync(RedisTestServer.Connection, new MovingClock(Noon));

    [RedisFact]
    public Task Redis_the_text_comes_back_at_midnight_ist() => MidnightAsync(RedisTestServer.Connection, new MovingClock(Noon));

    [RedisFact]
    public async Task Redis_key_lives_until_the_next_midnight_ist()
    {
        var clock = new MovingClock(DateTime.UtcNow);
        var user = Guid.NewGuid();
        var slot = await Quota(RedisTestServer.Connection, clock).TakeAsync(user, Guid.NewGuid());
        var ttl = await RedisTestServer.Connection.GetDatabase().KeyTimeToLiveAsync(DirectTextDay.Key(user, slot.Day));
        Assert.NotNull(ttl);
        var left = DirectTextDay.ResetsAtUtc(slot.Day) - DateTime.UtcNow;
        Assert.InRange(ttl!.Value, left - TimeSpan.FromSeconds(5), left + TimeSpan.FromSeconds(5));
        Assert.True(ttl.Value <= TimeSpan.FromHours(24));
    }
}
