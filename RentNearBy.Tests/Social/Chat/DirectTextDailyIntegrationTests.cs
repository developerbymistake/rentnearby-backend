using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Join;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;
using StackExchange.Redis;

namespace RentNearBy.Tests.Social.Chat;

// Owner 2026-12-02: ONE free Direct text per IST day per Free traveller over all Direct rooms (friend or not), Plus unlimited,
// group rooms unchanged. Every scenario runs with the counter in Redis (in-memory model) and without Redis (the database
// decides under the sender lock). Needs RENTNEARBY_TEST_DB; skipped without it.
public class DirectTextDailyIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialChatService Chat(ApplicationDbContext ctx, DirectTextRedis? redis = null, ISeekerLimits? limits = null,
        RecordingSocialRealtime? realtime = null)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx, realtime);
        return new(ctx, limits ?? SocialTestSeams.Limits(10), new NoticeWriter(ctx), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new InMemoryRateLimitService(),
            SocialTestSeams.DirectQuota(ctx, redis: redis?.Connection));
    }

    private static ISeekerLimits Plus => SocialTestSeams.Limits(10, plus: true);

    private static ISeekerLimits PaymentOff => new FixedSeekerLimits(SocialTestSeams.SeekerLimitsOf(10) with { CanUpgrade = false });

    private static DirectTextRedis? Store(bool redis) => redis ? new DirectTextRedis() : null;

    private async Task<List<Guid>> PeopleAsync(int n)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n);
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id);
        return ids;
    }

    // Yesterday in IST: the stored texts of the sender move back a day and his counter key of today is dropped.
    private static async Task NextDayAsync(ApplicationDbContext ctx, DirectTextRedis? redis, Guid sender)
    {
        await ctx.Set<ChatMessage>().Where(m => m.SenderId == sender)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, m => m.CreatedAt.AddDays(-1)));
        redis?.Sets.Remove(DirectTextDay.Key(sender, DirectTextDay.Of(DateTime.UtcNow)));
    }

    private static Task<int> TextsOfAsync(ApplicationDbContext ctx, Guid sender)
        => ctx.Set<ChatMessage>().AsNoTracking().CountAsync(m => m.SenderId == sender);

    private static string? LockOf(SocialHubEvent e) => (string?)e.Payload.GetType().GetProperty("lock")?.GetValue(e.Payload);

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Free_sends_one_direct_text_a_day_to_anyone_and_every_direct_room_locks(bool withRedis)
    {
        var p = await PeopleAsync(4);
        await using var ctx = CreateContext();
        await FriendSeed.FriendsAsync(ctx, p[0], [p[3]]);
        var redis = Store(withRedis);
        // Yesterday's chat with a friend: an open room of today.
        var friendRoom = (await Chat(ctx, redis).StartAsync(p[0], p[3], Guid.NewGuid(), "Hi friend")).Value!.Room.RoomId;
        await NextDayAsync(ctx, redis, p[0]);
        Assert.Equal(ChatLocks.None, (await Chat(ctx, redis).RoomAsync(p[0], friendRoom))!.Lock);
        var before = (await Chat(ctx, redis).WithUserAsync(p[0], p[1])).Value!;
        Assert.Equal((ChatLocks.None, 0, 1), (before.Lock, before.FreeText!.Used, before.FreeText.Limit));

        var started = await Chat(ctx, redis).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi, going to Manali too?");
        Assert.True(started.Ok, started.ErrorType);
        Assert.Equal(ChatLocks.Plus, started.Value!.Room.Lock);

        // A stranger, a friend, the same room: no second text today.
        var stranger = await Chat(ctx, redis).StartAsync(p[0], p[2], Guid.NewGuid(), "Hello");
        Assert.Equal(SocialErrorTypes.PlusRequired, stranger.ErrorType);
        Assert.Equal(403, SocialErrorTypes.StatusOf(stranger.ErrorType!));
        var resetsAt = DirectTextDay.ResetsAtUtc(DirectTextDay.Of(DateTime.UtcNow));
        Assert.Equal(resetsAt, (DateTime)stranger.ErrorData!.GetType().GetProperty("availableAt")!.GetValue(stranger.ErrorData)!);
        Assert.Equal(1, (int)stranger.ErrorData.GetType().GetProperty("limit")!.GetValue(stranger.ErrorData)!);
        Assert.Equal(SocialErrorTypes.PlusRequired, (await Chat(ctx, redis).SendAsync(p[0], friendRoom, Guid.NewGuid(), "You there?")).ErrorType);
        Assert.Equal(SocialErrorTypes.PlusRequired,
            (await Chat(ctx, redis).SendAsync(p[0], started.Value.Room.RoomId, Guid.NewGuid(), "hello?")).ErrorType);
        Assert.Equal(2, await ctx.Set<ChatRoom>().AsNoTracking().CountAsync(r => r.RequestedByUserId == p[0]));   // no room for the refused start
        Assert.Equal(2, await TextsOfAsync(ctx, p[0]));   // yesterday's and today's

        // The lock of the list, the room and the preflight all come from the same day state.
        var list = await Chat(ctx, redis).RoomsAsync(p[0], ChatBuckets.People, null, 30);
        Assert.Equal(2, list.Items.Count);
        Assert.All(list.Items, r => Assert.Equal((ChatLocks.Plus, false), (r.Lock, r.CanSend)));
        Assert.Equal((1, 1, resetsAt), (list.FreeText!.Limit, list.FreeText.Used, list.FreeText.ResetsAt));
        Assert.Equal(ChatLocks.Plus, (await Chat(ctx, redis).RoomAsync(p[0], friendRoom))!.Lock);
        var after = (await Chat(ctx, redis).WithUserAsync(p[0], p[2])).Value!;
        Assert.Equal((ChatLocks.Plus, 1), (after.Lock, after.FreeText!.Used));

        // The receiver has his own text: his rooms are open and his reply the same day never unlocks the sender.
        Assert.Equal(ChatLocks.None, (await Chat(ctx, redis).RoomAsync(p[1], started.Value.Room.RoomId))!.Lock);
        Assert.True((await Chat(ctx, redis).SendAsync(p[1], started.Value.Room.RoomId, Guid.NewGuid(), "Yes!")).Ok);
        Assert.Equal(ChatLocks.Plus, (await Chat(ctx, redis).RoomAsync(p[0], started.Value.Room.RoomId))!.Lock);
        Assert.Equal(SocialErrorTypes.PlusRequired, (await Chat(ctx, redis).SendAsync(p[1], started.Value.Room.RoomId, Guid.NewGuid(), "Plan?")).ErrorType);
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_text_is_back_on_the_next_ist_day(bool withRedis)
    {
        var p = await PeopleAsync(3);
        await using var ctx = CreateContext();
        await FriendSeed.FriendsAsync(ctx, p[0], [p[1], p[2]]);
        var redis = Store(withRedis);
        var room = (await Chat(ctx, redis).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi")).Value!.Room.RoomId;
        Assert.Equal(SocialErrorTypes.PlusRequired, (await Chat(ctx, redis).SendAsync(p[0], room, Guid.NewGuid(), "Again")).ErrorType);

        await NextDayAsync(ctx, redis, p[0]);
        Assert.Equal(ChatLocks.None, (await Chat(ctx, redis).RoomAsync(p[0], room))!.Lock);
        Assert.Equal(0, (await Chat(ctx, redis).RoomsAsync(p[0], ChatBuckets.People, null, 30)).FreeText!.Used);
        Assert.True((await Chat(ctx, redis).SendAsync(p[0], room, Guid.NewGuid(), "Good morning")).Ok);
        Assert.Equal(SocialErrorTypes.PlusRequired, (await Chat(ctx, redis).StartAsync(p[0], p[2], Guid.NewGuid(), "Hi")).ErrorType);
    }

    // The database path reads the IST day: a text stored one millisecond before 00:00 IST is yesterday's.
    [IntegrationFact]
    public async Task Database_day_starts_at_midnight_ist()
    {
        var p = await PeopleAsync(2);
        await using var ctx = CreateContext();
        await FriendSeed.FriendsAsync(ctx, p[0], [p[1]]);
        var room = (await Chat(ctx).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi")).Value!.Room.RoomId;
        var quota = SocialTestSeams.DirectQuota(ctx);
        var start = DirectTextDay.StartUtc(DirectTextDay.Of(DateTime.UtcNow));

        await ctx.Set<ChatMessage>().Where(m => m.SenderId == p[0]).ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, start));
        Assert.True(await quota.SpentAsync(p[0]));
        await ctx.Set<ChatMessage>().Where(m => m.SenderId == p[0]).ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, start.AddMilliseconds(-1)));
        Assert.False(await quota.SpentAsync(p[0]));
        Assert.True((await Chat(ctx).SendAsync(p[0], room, Guid.NewGuid(), "Good morning")).Ok);
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Plus_and_payment_off_send_freely_and_never_touch_the_counter(bool withRedis)
    {
        var p = await PeopleAsync(4);
        await using var ctx = CreateContext();
        await FriendSeed.FriendsAsync(ctx, p[0], [p[1], p[2]]);
        await FriendSeed.FriendsAsync(ctx, p[3], [p[1], p[2]]);
        var redis = Store(withRedis);
        foreach (var (sender, limits) in new[] { (p[0], Plus), (p[3], PaymentOff) }) // batch-loop: two senders
        {
            var first = await Chat(ctx, redis, limits).StartAsync(sender, p[1], Guid.NewGuid(), "One");
            Assert.True(first.Ok, first.ErrorType);
            Assert.Equal(ChatLocks.None, first.Value!.Room.Lock);
            Assert.True((await Chat(ctx, redis, limits).SendAsync(sender, first.Value.Room.RoomId, Guid.NewGuid(), "Two")).Ok);
            Assert.True((await Chat(ctx, redis, limits).StartAsync(sender, p[2], Guid.NewGuid(), "Three")).Ok);
            var list = await Chat(ctx, redis, limits).RoomsAsync(sender, ChatBuckets.People, null, 30);
            Assert.Null(list.FreeText);
            Assert.All(list.Items, r => Assert.Equal(ChatLocks.None, r.Lock));
            Assert.Null((await Chat(ctx, redis, limits).WithUserAsync(sender, p[1])).Value!.FreeText);
        }
        if (redis is not null)
        {
            Assert.Empty(redis.Sets);
            Assert.Empty(redis.Log);
        }
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Group_rooms_keep_their_own_rule_and_never_use_the_day_text(bool withRedis)
    {
        await using var ctx = CreateContext();
        var redis = Store(withRedis);
        var kit = new OutingJoinKit(ctx, SocialTestSeams.Limits(4));
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly, seats: OutingLimits.SeatsMax);
        var code = await ctx.Trips.Where(t => t.Id == trip).Select(t => t.InviteCode).SingleAsync();
        var member = await OutingJoinKit.SeekerAsync(ctx);
        Assert.True((await kit.Links.RedeemAsync(member, new RedeemInviteRequest { Code = code.ToString("N"), ClientRequestId = Guid.NewGuid() })).Ok);
        var room = await ctx.Set<ChatRoom>().Where(r => r.TripId == trip).Select(r => r.Id).SingleAsync();
        var chat = Chat(ctx, redis, SocialTestSeams.Limits(4));

        // The group message does not spend the Direct text, and the spent Direct text does not close the group room.
        Assert.True((await chat.SendAsync(owner, room, Guid.NewGuid(), "Meet at 7.")).Ok);
        if (redis is not null) Assert.Empty(redis.Log);
        var direct = await chat.StartAsync(owner, member, Guid.NewGuid(), "Hi, see you there");
        Assert.True(direct.Ok, direct.ErrorType);
        Assert.Equal(SocialErrorTypes.PlusRequired, (await chat.SendAsync(owner, direct.Value!.Room.RoomId, Guid.NewGuid(), "Again")).ErrorType);

        Assert.True((await chat.StartAsync(member, owner, Guid.NewGuid(), "Sure")).Ok);
        var memberTrip = (await chat.TripRoomAsync(member, trip))!;
        Assert.Equal(ChatLocks.None, memberTrip.Lock);
        Assert.True((await chat.SendAsync(member, room, Guid.NewGuid(), "Hello all.")).Ok);
        // One message per group room for a member without the group switch, as before.
        Assert.Equal(SocialErrorTypes.PlusRequired, (await chat.SendAsync(member, room, Guid.NewGuid(), "Again.")).ErrorType);
        Assert.Null((await chat.RoomsAsync(member, ChatBuckets.Trips, null, 30)).FreeText);
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_retry_with_the_same_client_id_is_one_message_and_one_slot(bool withRedis)
    {
        var p = await PeopleAsync(3);
        await using var ctx = CreateContext();
        var redis = Store(withRedis);
        var client = Guid.NewGuid();
        var first = await Chat(ctx, redis).StartAsync(p[0], p[1], client, "Hi there");
        var again = await Chat(ctx, redis).StartAsync(p[0], p[1], client, "Hi there");
        Assert.True(first.Ok && again.Ok, again.ErrorType);
        Assert.True(again.Value!.IntoExistingRoom);
        Assert.Equal(first.Value!.Message.Seq, again.Value.Message.Seq);
        var third = await Chat(ctx, redis).SendAsync(p[0], first.Value.Room.RoomId, client, "Hi there");
        Assert.Equal(first.Value.Message.Seq, third.Value!.Seq);
        Assert.Equal(1, await TextsOfAsync(ctx, p[0]));
        if (redis is not null) Assert.Equal(1, redis.Used(DirectTextDay.Key(p[0], DirectTextDay.Of(DateTime.UtcNow))));
        Assert.Equal(SocialErrorTypes.PlusRequired, (await Chat(ctx, redis).StartAsync(p[0], p[2], Guid.NewGuid(), "Hello")).ErrorType);
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_sends_at_once_store_one_text(bool withRedis)
    {
        var p = await PeopleAsync(7);
        var redis = Store(withRedis);
        async Task<BuddyResult<RentNearBy.Core.DTOs.Social.StartedChatDto>> StartAsync(Guid to, Guid client)
        {
            await using var ctx = CreateContext();
            return await Chat(ctx, redis).StartAsync(p[0], to, client, "Hi");
        }

        // Six different people at once: one text.
        var results = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => Task.Run(() => StartAsync(p[i], Guid.NewGuid()))));
        Assert.Equal(1, results.Count(r => r.Ok));
        Assert.All(results.Where(r => !r.Ok), r => Assert.Contains(r.ErrorType, new[] { SocialErrorTypes.PlusRequired, SocialErrorTypes.TooManyRequests }));
        Assert.Contains(results, r => r.ErrorType == SocialErrorTypes.PlusRequired);
        await using var read = CreateContext();
        Assert.Equal(1, await TextsOfAsync(read, p[0]));
        Assert.Equal(1, await read.Set<ChatRoom>().AsNoTracking().CountAsync(r => r.RequestedByUserId == p[0]));
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_same_message_sent_twice_at_once_is_stored_once_and_both_calls_succeed(bool withRedis)
    {
        var p = await PeopleAsync(2);
        var redis = Store(withRedis);
        var client = Guid.NewGuid();
        async Task<BuddyResult<RentNearBy.Core.DTOs.Social.StartedChatDto>> StartAsync()
        {
            await using var ctx = CreateContext();
            return await Chat(ctx, redis).StartAsync(p[1], p[0], client, "Hi");
        }

        var results = await Task.WhenAll(Task.Run(StartAsync), Task.Run(StartAsync));
        Assert.All(results, r => Assert.True(r.Ok, r.ErrorType));
        Assert.Equal(results[0].Value!.Message.Seq, results[1].Value!.Message.Seq);
        await using var read = CreateContext();
        Assert.Equal(1, await TextsOfAsync(read, p[1]));
        if (redis is not null) Assert.Equal(1, redis.Used(DirectTextDay.Key(p[1], DirectTextDay.Of(DateTime.UtcNow))));
    }

    // X2-02: both causes of a Direct "plus" lock reach the app on the room itself (room read and rooms page), so it can tell
    // "the day text is used, back at resetsAt" from "waits on his own request" without a second call.
    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_room_carries_the_day_text_fact_for_both_plus_causes(bool withRedis)
    {
        var p = await PeopleAsync(3);
        await using var ctx = CreateContext();
        await FriendSeed.FriendsAsync(ctx, p[0], [p[2]]);
        var redis = Store(withRedis);
        var resetsAt = DirectTextDay.ResetsAtUtc(DirectTextDay.Of(DateTime.UtcNow));

        // Day 1: the request to a stranger is the day text, so both causes hold.
        var waiting = (await Chat(ctx, redis).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi, going to Manali too?")).Value!.Room;
        Assert.Equal((ChatLocks.Plus, ChatRoomStatuses.Request, true), (waiting.Lock, waiting.Status, waiting.IStarted));
        Assert.Equal((1, 1, resetsAt), (waiting.FreeText!.Limit, waiting.FreeText.Used, waiting.FreeText.ResetsAt));

        // A later day (a friend chat opened in between), nothing sent today: the request room stays plus with an unused day
        // text (the request wait, nothing unlocks it at midnight) while the friend room is open.
        await NextDayAsync(ctx, redis, p[0]);
        var friendRoom = (await Chat(ctx, redis).StartAsync(p[0], p[2], Guid.NewGuid(), "Hi friend")).Value!.Room.RoomId;
        await NextDayAsync(ctx, redis, p[0]);
        var read = (await Chat(ctx, redis).RoomAsync(p[0], waiting.RoomId))!;
        Assert.Equal((ChatLocks.Plus, ChatRoomStatuses.Request, 0), (read.Lock, read.Status, read.FreeText!.Used));
        var open = (await Chat(ctx, redis).RoomAsync(p[0], friendRoom))!;
        Assert.Equal((ChatLocks.None, 0, resetsAt), (open.Lock, open.FreeText!.Used, open.FreeText.ResetsAt));

        // The day text is used in the friend room: that room is plus with used = limit (back at resetsAt).
        Assert.True((await Chat(ctx, redis).SendAsync(p[0], friendRoom, Guid.NewGuid(), "Good morning")).Ok);
        var page = await Chat(ctx, redis).RoomsAsync(p[0], ChatBuckets.People, null, 30);
        var spentRoom = page.Items.Single(r => r.RoomId == friendRoom);
        Assert.Equal((ChatLocks.Plus, ChatRoomStatuses.Active, 1, 1), (spentRoom.Lock, spentRoom.Status, spentRoom.FreeText!.Used, spentRoom.FreeText.Limit));
        Assert.Equal(resetsAt, spentRoom.FreeText.ResetsAt);
        Assert.All(page.Items, r => Assert.Equal(page.FreeText!.Used, r.FreeText!.Used));
        var stillWaiting = page.Items.Single(r => r.RoomId == waiting.RoomId);
        Assert.Equal((ChatLocks.Plus, ChatRoomStatuses.Request, true), (stillWaiting.Lock, stillWaiting.Status, stillWaiting.IStarted));

        // The receiver of the request sees his own fact; Plus and payment off get none.
        Assert.Equal(0, (await Chat(ctx, redis).RoomAsync(p[1], waiting.RoomId))!.FreeText!.Used);
        Assert.Null((await Chat(ctx, redis, Plus).RoomAsync(p[0], friendRoom))!.FreeText);
        Assert.Null((await Chat(ctx, redis, PaymentOff).RoomsAsync(p[0], ChatBuckets.People, null, 30)).Items[0].FreeText);
    }

    // A send the room refuses (the starter still waits on his request) stores nothing and gives the day's text back.
    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_send_keeps_the_day_text(bool withRedis)
    {
        var p = await PeopleAsync(3);
        await using var ctx = CreateContext();
        var redis = Store(withRedis);
        var waiting = (await Chat(ctx, redis).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi, going to Manali too?")).Value!.Room.RoomId;
        await NextDayAsync(ctx, redis, p[0]);
        Assert.Equal(ChatLocks.Plus, (await Chat(ctx, redis).RoomAsync(p[0], waiting))!.Lock);   // the request rule, not the day text

        var refused = await Chat(ctx, redis).SendAsync(p[0], waiting, Guid.NewGuid(), "hello?");
        Assert.Equal(SocialErrorTypes.PlusRequired, refused.ErrorType);
        Assert.Equal(1, await TextsOfAsync(ctx, p[0]));
        if (redis is not null) Assert.Equal(0, redis.Used(DirectTextDay.Key(p[0], DirectTextDay.Of(DateTime.UtcNow))));
        Assert.Equal(0, (await Chat(ctx, redis).WithUserAsync(p[0], p[2])).Value!.FreeText!.Used);

        // A person who does not exist costs nothing either.
        Assert.Equal(SocialErrorTypes.PersonNotFound, (await Chat(ctx, redis).StartAsync(p[0], Guid.NewGuid(), Guid.NewGuid(), "Hi")).ErrorType);
        Assert.Equal(SocialErrorTypes.RoomNotFound, (await Chat(ctx, redis).SendAsync(p[0], Guid.NewGuid(), Guid.NewGuid(), "Hi")).ErrorType);
        Assert.True((await Chat(ctx, redis).StartAsync(p[0], p[2], Guid.NewGuid(), "Hi")).Ok);
    }

    // Server authority: a room the caller is not in answers RoomNotFound whatever his day state, and costs nothing.
    [IntegrationFact]
    public async Task A_room_of_other_people_is_not_found_and_costs_no_slot()
    {
        var p = await PeopleAsync(3);
        await using var ctx = CreateContext();
        var redis = new DirectTextRedis();
        var room = (await Chat(ctx, redis).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi")).Value!.Room.RoomId;
        var outsider = await Chat(ctx, redis).SendAsync(p[2], room, Guid.NewGuid(), "Let me in");
        Assert.Equal(SocialErrorTypes.RoomNotFound, outsider.ErrorType);
        Assert.Equal(0, redis.Used(DirectTextDay.Key(p[2], DirectTextDay.Of(DateTime.UtcNow))));
        Assert.Null(await Chat(ctx, redis).RoomAsync(p[2], room));
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reply_unlocks_the_free_starter_only_while_his_day_text_is_unused(bool withRedis)
    {
        var p = await PeopleAsync(5);
        await using var ctx = CreateContext();
        var redis = Store(withRedis);
        await FriendSeed.FriendsAsync(ctx, p[3], [p[4]]);

        // p0 asked yesterday and has today's text; p3 asked yesterday and used today's text on a friend.
        var open = (await Chat(ctx, redis).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi")).Value!.Room.RoomId;
        var spent = (await Chat(ctx, redis).StartAsync(p[3], p[2], Guid.NewGuid(), "Hi")).Value!.Room.RoomId;
        await NextDayAsync(ctx, redis, p[0]);
        await NextDayAsync(ctx, redis, p[3]);
        Assert.True((await Chat(ctx, redis).StartAsync(p[3], p[4], Guid.NewGuid(), "Morning")).Ok);

        var realtime = new RecordingSocialRealtime();
        Assert.True((await Chat(ctx, redis, realtime: realtime).SendAsync(p[1], open, Guid.NewGuid(), "Yes!")).Ok);
        Assert.Equal(ChatLocks.None, LockOf(realtime.Sent.Single(e => e.UserId == p[0] && e.Event == SocialHubEventNames.DmRoomChanged)));
        Assert.Equal(ChatLocks.Plus, LockOf(realtime.Sent.Single(e => e.UserId == p[1] && e.Event == SocialHubEventNames.DmRoomChanged)));
        Assert.Equal(ChatLocks.None, (await Chat(ctx, redis).RoomAsync(p[0], open))!.Lock);
        Assert.True((await Chat(ctx, redis).SendAsync(p[0], open, Guid.NewGuid(), "Great")).Ok);

        realtime.Sent.Clear();
        Assert.True((await Chat(ctx, redis, realtime: realtime).SendAsync(p[2], spent, Guid.NewGuid(), "Yes!")).Ok);
        Assert.Equal(ChatLocks.Plus, LockOf(realtime.Sent.Single(e => e.UserId == p[3] && e.Event == SocialHubEventNames.DmRoomChanged)));
        Assert.Equal(ChatLocks.Plus, (await Chat(ctx, redis).RoomAsync(p[3], spent))!.Lock);
    }

    // Owner: no repeated database hits. With the counter in Redis the list and the room read no message row for the lock.
    [IntegrationFact]
    public async Task With_redis_the_lock_state_reads_no_message_table()
    {
        var p = await PeopleAsync(2);
        await using (var seed = CreateContext())
            Assert.True((await Chat(seed, new DirectTextRedis()).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi")).Ok);
        await using var ctx = Db.CreateCountingContext(out var counter);
        var redis = new DirectTextRedis();
        var chat = Chat(ctx, redis);
        counter.Reset();
        await chat.RoomsAsync(p[0], ChatBuckets.People, null, 30);
        await chat.WithUserAsync(p[0], p[1]);
        Assert.DoesNotContain(counter.Commands, sql => sql.Contains("mm.\"SentCount\" > 0", StringComparison.Ordinal));
        Assert.Equal(["SetLengthAsync", "SetLengthAsync"], redis.Log);

        // Redis stopped: ONE database statement per call decides instead.
        redis.Down();
        var down = Chat(ctx, redis);
        counter.Reset();
        await down.RoomsAsync(p[0], ChatBuckets.People, null, 30);
        Assert.Equal(1, counter.Commands.Count(sql => sql.Contains("mm.\"SentCount\" > 0", StringComparison.Ordinal)));
    }

    // Redis stops between two sends: the database still knows today's text.
    [IntegrationFact]
    public async Task A_stopped_redis_falls_back_to_the_database_and_stays_correct()
    {
        var p = await PeopleAsync(3);
        await using var ctx = CreateContext();
        var redis = new DirectTextRedis();
        Assert.True((await Chat(ctx, redis).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi")).Ok);
        redis.Down();
        Assert.Equal(SocialErrorTypes.PlusRequired, (await Chat(ctx, redis).StartAsync(p[0], p[2], Guid.NewGuid(), "Hello")).ErrorType);
        Assert.Equal(ChatLocks.Plus, (await Chat(ctx, redis).WithUserAsync(p[0], p[2])).Value!.Lock);
        Assert.True((await Chat(ctx, redis).StartAsync(p[2], p[0], Guid.NewGuid(), "Hello")).Ok);
        Assert.Equal(SocialErrorTypes.PlusRequired, (await Chat(ctx, redis).StartAsync(p[2], p[1], Guid.NewGuid(), "Hello")).ErrorType);
    }

    // G17: Redis is down for the day's text and comes back with an empty key. The database confirms the granted slot, the
    // second text is refused, and the stored text goes back into Redis so the store alone answers from then on.
    [IntegrationFact]
    public async Task A_text_sent_while_redis_was_down_is_written_back_when_redis_returns()
    {
        var p = await PeopleAsync(4);
        await using var ctx = CreateContext();
        var redis = new DirectTextRedis();
        var key = DirectTextDay.Key(p[0], DirectTextDay.Of(DateTime.UtcNow));
        redis.Down();
        var outage = Guid.NewGuid();
        var first = await Chat(ctx, redis).StartAsync(p[0], p[1], outage, "Hi");
        Assert.True(first.Ok, first.ErrorType);
        Assert.Empty(redis.Sets);

        redis.Up();
        Assert.Equal(0, redis.Used(key));
        var second = await Chat(ctx, redis).StartAsync(p[0], p[2], Guid.NewGuid(), "Hello");
        Assert.Equal(SocialErrorTypes.PlusRequired, second.ErrorType);
        Assert.Equal(1, await TextsOfAsync(ctx, p[0]));
        Assert.Equal([outage.ToString("N")], redis.Sets[key].Members);

        // Redis alone decides now: one script, no message table.
        await using var counted = Db.CreateCountingContext(out var counter);
        redis.Log.Clear();
        counter.Reset();
        var third = await Chat(counted, redis).SendAsync(p[0], first.Value!.Room.RoomId, Guid.NewGuid(), "Again");
        Assert.Equal(SocialErrorTypes.PlusRequired, third.ErrorType);
        Assert.Equal(["ScriptEvaluateAsync"], redis.Log);
        Assert.DoesNotContain(counter.Commands, sql => sql.Contains("mm.\"SentCount\" > 0", StringComparison.Ordinal));
        Assert.Equal(ChatLocks.Plus, (await Chat(ctx, redis).WithUserAsync(p[0], p[3])).Value!.Lock);
        Assert.Equal(1, redis.Used(key));
    }

    // G17, a send into an existing room: the same confirm and write back, and a retry of the stored message is one message.
    [IntegrationFact]
    public async Task A_room_send_while_redis_was_down_is_written_back_and_its_retry_is_one_message()
    {
        var p = await PeopleAsync(2);
        await using var ctx = CreateContext();
        await FriendSeed.FriendsAsync(ctx, p[0], [p[1]]);
        var room = (await Chat(ctx, new DirectTextRedis()).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi")).Value!.Room.RoomId;
        await NextDayAsync(ctx, null, p[0]);
        var redis = new DirectTextRedis();
        var key = DirectTextDay.Key(p[0], DirectTextDay.Of(DateTime.UtcNow));
        redis.Down();
        var sentDown = Guid.NewGuid();
        var down = await Chat(ctx, redis).SendAsync(p[0], room, sentDown, "Morning");
        Assert.True(down.Ok, down.ErrorType);

        redis.Up();
        Assert.Equal(SocialErrorTypes.PlusRequired, (await Chat(ctx, redis).SendAsync(p[0], room, Guid.NewGuid(), "One more")).ErrorType);
        Assert.Equal([sentDown.ToString("N")], redis.Sets[key].Members);
        Assert.True((await Chat(ctx, redis).SendAsync(p[0], room, sentDown, "Morning")).Ok);
        Assert.Equal(2, await TextsOfAsync(ctx, p[0]));
        Assert.Equal(1, redis.Used(key));
    }

    // G17: the store misses the take (out of memory, no breaker) and answers again before the send ends: the stored text
    // takes its slot at settle time.
    [IntegrationFact]
    public async Task A_text_stored_on_the_database_path_takes_its_redis_slot_as_soon_as_redis_answers()
    {
        var p = await PeopleAsync(3);
        await using var ctx = CreateContext();
        var redis = new DirectTextRedis { OomNext = 1 };
        var client = Guid.NewGuid();
        Assert.True((await Chat(ctx, redis).StartAsync(p[0], p[1], client, "Hi")).Ok);
        Assert.Equal([client.ToString("N")], redis.Sets[DirectTextDay.Key(p[0], DirectTextDay.Of(DateTime.UtcNow))].Members);
        redis.Log.Clear();
        Assert.Equal(SocialErrorTypes.PlusRequired, (await Chat(ctx, redis).StartAsync(p[0], p[2], Guid.NewGuid(), "Hello")).ErrorType);
        Assert.Equal(["ScriptEvaluateAsync"], redis.Log);
    }

    // G17: on a normal day (Redis up all along) the confirm finds nothing and nothing is written back.
    [IntegrationFact]
    public async Task With_redis_up_the_confirm_reads_once_and_writes_nothing_back()
    {
        var p = await PeopleAsync(2);
        var redis = new DirectTextRedis();
        await using var ctx = Db.CreateCountingContext(out var counter);
        counter.Reset();
        Assert.True((await Chat(ctx, redis).StartAsync(p[0], p[1], Guid.NewGuid(), "Hi")).Ok);
        Assert.Equal(1, counter.Commands.Count(sql => sql.Contains("m.\"ClientMessageId\" <> @client", StringComparison.Ordinal)));
        Assert.DoesNotContain(counter.Commands, sql => sql.Contains("x.\"ClientMessageId\" AS \"Value\"", StringComparison.Ordinal));
        Assert.Single(redis.Log, command => command == "ScriptEvaluateAsync");
    }

    private static SocialChatService RealRedisChat(ApplicationDbContext ctx)
    {
        var afterCommit = SocialTestSeams.AfterCommit(ctx);
        return new(ctx, SocialTestSeams.Limits(10), new NoticeWriter(ctx), afterCommit, TimeProvider.System,
            NullLogger<SocialChatService>.Instance, SocialTestSeams.GroupChat(ctx, afterCommit), new InMemoryRateLimitService(),
            SocialTestSeams.DirectQuota(ctx, redis: RedisTestServer.Connection));
    }

    // Parity on a real Redis (REDIS_TEST_URL) with the real database: one text, the refused send gives it back, a retry is one.
    [IntegrationFact]
    public async Task Real_redis_parity_one_text_a_day_retry_and_release()
    {
        if (!RedisTestServer.IsAvailable) Assert.Skip(RedisTestServer.SkipReason);
        var p = await PeopleAsync(4);
        await using var ctx = CreateContext();
        IDatabase redis = RedisTestServer.Connection.GetDatabase();
        string Key(Guid user) => DirectTextDay.Key(user, DirectTextDay.Of(DateTime.UtcNow));

        var client = Guid.NewGuid();
        var first = await RealRedisChat(ctx).StartAsync(p[0], p[1], client, "Hi");
        Assert.True(first.Ok, first.ErrorType);
        Assert.True((await RealRedisChat(ctx).StartAsync(p[0], p[1], client, "Hi")).Ok);
        Assert.Equal(1, await redis.SetLengthAsync(Key(p[0])));
        Assert.Equal(SocialErrorTypes.PlusRequired, (await RealRedisChat(ctx).StartAsync(p[0], p[2], Guid.NewGuid(), "Hello")).ErrorType);
        Assert.Equal(ChatLocks.Plus, (await RealRedisChat(ctx).RoomAsync(p[0], first.Value!.Room.RoomId))!.Lock);
        Assert.Equal(1, await TextsOfAsync(ctx, p[0]));

        // p3 waits on yesterday's request: today's send there is refused and his slot comes back.
        var waiting = (await RealRedisChat(ctx).StartAsync(p[3], p[1], Guid.NewGuid(), "Hi")).Value!.Room.RoomId;
        await ctx.Set<ChatMessage>().Where(m => m.SenderId == p[3]).ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, m => m.CreatedAt.AddDays(-1)));
        await redis.KeyDeleteAsync(Key(p[3]));
        Assert.Equal(SocialErrorTypes.PlusRequired, (await RealRedisChat(ctx).SendAsync(p[3], waiting, Guid.NewGuid(), "hello?")).ErrorType);
        Assert.Equal(0, await redis.SetLengthAsync(Key(p[3])));
        Assert.True((await RealRedisChat(ctx).StartAsync(p[3], p[2], Guid.NewGuid(), "Hi")).Ok);
        Assert.Equal(1, await redis.SetLengthAsync(Key(p[3])));
    }
}
