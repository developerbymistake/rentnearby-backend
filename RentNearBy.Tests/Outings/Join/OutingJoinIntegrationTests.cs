using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Join;

// Join requests of public outings, the one-tap join of a friend on a friends outing, accept re-checks and the seat race
// (06 section 4.1, ARCH J3). Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it.
public class OutingJoinIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static JoinRequestBody Ask(string? note = null) => new() { ClientRequestId = Guid.NewGuid(), Note = note };

    [IntegrationFact]
    public async Task Request_then_accept_makes_a_member_with_a_seat_and_a_chat_line()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var me = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner);
        var kit = new OutingJoinKit(ctx);

        var sent = await kit.Joins.SendAsync(me, trip, Ask());
        Assert.True(sent.Ok, sent.ErrorType);
        Assert.Equal(OutingJoinStates.Requested, sent.Value!.State);
        Assert.Contains(kit.Hints.PlanChanged, h => h.TripId == trip && h.Scope == OutingLive.Requests && h.UserIds.Contains(owner));

        var accepted = await kit.Joins.AcceptAsync(owner, sent.Value.RequestId!.Value);
        Assert.True(accepted.Ok, accepted.ErrorType);
        Assert.Equal(1, await ctx.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
        Assert.Equal(TripJoinedVia.Request,
            await ctx.Set<TripMember>().Where(m => m.TripId == trip && m.UserId == me).Select(m => m.JoinedVia).SingleAsync());
        Assert.True(await ctx.Set<ChatRoomMember>().AnyAsync(m => m.RoomId == accepted.Value!.RoomId && m.UserId == me && m.LeftAt == null));
        Assert.True(await ctx.Set<UserNotice>().AnyAsync(n => n.UserId == me && n.Kind == NoticeKinds.JoinAccepted && n.TripId == trip));
    }

    [IntegrationFact]
    public async Task Friend_of_the_owner_joins_a_friends_outing_directly_without_a_request()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var friend = await OutingJoinKit.SeekerAsync(ctx);
        await FriendSeed.FriendsAsync(ctx, owner, [friend]);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.Friends);
        var kit = new OutingJoinKit(ctx);

        var joined = await kit.Joins.SendAsync(friend, trip, Ask());
        Assert.True(joined.Ok, joined.ErrorType);
        Assert.Equal(OutingJoinStates.Joined, joined.Value!.State);
        Assert.False(await ctx.Set<TripJoinRequest>().AnyAsync(r => r.TripId == trip));
        Assert.True(await ctx.Set<UserNotice>().AnyAsync(n => n.UserId == owner && n.Kind == NoticeKinds.FriendJoined));
        // A replay is state-idempotent.
        Assert.Equal(OutingJoinStates.Joined, (await kit.Joins.SendAsync(friend, trip, Ask())).Value!.State);
    }

    [IntegrationFact]
    public async Task Stranger_on_a_friends_outing_and_anyone_on_a_private_outing_get_the_one_404()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var stranger = await OutingJoinKit.SeekerAsync(ctx);
        var friends = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.Friends);
        var priv = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.InviteOnly);
        var kit = new OutingJoinKit(ctx);

        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Joins.SendAsync(stranger, friends, Ask())).ErrorType);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Joins.SendAsync(stranger, priv, Ask())).ErrorType);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Joins.SendAsync(stranger, Guid.NewGuid(), Ask())).ErrorType);
    }

    [IntegrationFact]
    public async Task Gender_full_banned_and_declined_are_refused_with_their_types()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx, SocialGenders.Female);
        var man = await OutingJoinKit.SeekerAsync(ctx);
        var woman = await OutingJoinKit.SeekerAsync(ctx, SocialGenders.Female);
        var womenOnly = await OutingJoinKit.OutingAsync(ctx, owner, joinGender: JoinGenders.Women);
        var kit = new OutingJoinKit(ctx);

        var refused = await kit.Joins.SendAsync(man, womenOnly, Ask());
        Assert.Equal(SocialErrorTypes.TripGenderMismatch, refused.ErrorType);

        var full = await OutingJoinKit.OutingAsync(ctx, owner, seats: 1);
        var first = await kit.Joins.SendAsync(woman, full, Ask());
        Assert.True((await kit.Joins.AcceptAsync(owner, first.Value!.RequestId!.Value)).Ok);
        Assert.Equal(SocialErrorTypes.TripFull, (await kit.Joins.SendAsync(man, full, Ask())).ErrorType);

        Assert.True((await kit.Members.RemoveAsync(full, owner, woman)).Ok);
        Assert.Equal(SocialErrorTypes.CannotRejoin, (await kit.Joins.SendAsync(woman, full, Ask())).ErrorType);

        var open = await OutingJoinKit.OutingAsync(ctx, owner);
        var asked = await kit.Joins.SendAsync(man, open, Ask());
        Assert.True((await kit.Joins.DeclineAsync(owner, asked.Value!.RequestId!.Value)).Ok);
        Assert.Equal(SocialErrorTypes.AskAgainLater, (await kit.Joins.SendAsync(man, open, Ask())).ErrorType);
    }

    [IntegrationFact]
    public async Task Open_requests_are_capped_by_the_plan_key_and_a_cancel_frees_one()
    {
        await using var ctx = CreateContext();
        var me = await OutingJoinKit.SeekerAsync(ctx);
        var trips = new List<Guid>();
        for (var i = 0; i < 4; i++) trips.Add(await OutingJoinKit.OutingAsync(ctx, await OutingJoinKit.SeekerAsync(ctx)));
        var kit = new OutingJoinKit(ctx);

        for (var i = 0; i < 3; i++) Assert.True((await kit.Joins.SendAsync(me, trips[i], Ask())).Ok);
        var capped = await kit.Joins.SendAsync(me, trips[3], Ask());
        Assert.Equal(SocialErrorTypes.JoinRequestLimit, capped.ErrorType);

        await kit.Joins.CancelMineAsync(me, trips[0]);
        Assert.True((await kit.Joins.SendAsync(me, trips[3], Ask())).Ok);
    }

    // RR-3: joining never uses a plan slot of the joiner.
    [IntegrationFact]
    public async Task A_user_at_his_plan_limit_can_still_join_and_be_invited()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var me = await OutingJoinKit.SeekerAsync(ctx);
        for (var i = 0; i < 4; i++) await OutingSeed.PlanAsync(ctx, me);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner);
        var kit = new OutingJoinKit(ctx, SocialTestSeams.Limits(4));

        var sent = await kit.Joins.SendAsync(me, trip, Ask());
        Assert.True(sent.Ok, sent.ErrorType);
        Assert.True((await kit.Joins.AcceptAsync(owner, sent.Value!.RequestId!.Value)).Ok);
    }

    [IntegrationFact]
    public async Task Replay_with_the_same_client_id_returns_the_first_request_and_another_body_is_refused()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var me = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner);
        var kit = new OutingJoinKit(ctx);
        var body = Ask();

        var first = await kit.Joins.SendAsync(me, trip, body);
        var again = await kit.Joins.SendAsync(me, trip, body);
        Assert.Equal(first.Value!.RequestId, again.Value!.RequestId);
        var other = await kit.Joins.SendAsync(me, trip, new JoinRequestBody { ClientRequestId = body.ClientRequestId, Note = "Different note here" });
        Assert.Equal(SocialErrorTypes.InvalidPlan, other.ErrorType);
    }

    // Parallel accepts on the last seat: exactly one wins, MemberCount never passes Seats.
    [IntegrationFact]
    public async Task Parallel_accepts_on_the_last_seat_end_with_one_member()
    {
        Guid owner, trip;
        var requests = new List<Guid>();
        await using (var ctx = CreateContext())
        {
            owner = await OutingJoinKit.SeekerAsync(ctx);
            trip = await OutingJoinKit.OutingAsync(ctx, owner, seats: 1);
            for (var i = 0; i < 5; i++)
            {
                var asker = await OutingJoinKit.SeekerAsync(ctx);
                requests.Add(await OutingSeed.JoinRequestAsync(ctx, trip, owner, asker));
            }
        }
        var results = await Task.WhenAll(requests.Select(async id =>
        {
            await using var ctx = CreateContext();
            return await new OutingJoinKit(ctx).Joins.AcceptAsync(owner, id);
        }));
        Assert.Equal(1, results.Count(r => r.Ok));
        // The winner takes the last seat and closes the other requests, so a later accept finds its request gone.
        Assert.All(results.Where(r => !r.Ok), r => Assert.Contains(r.ErrorType,
            new[] { SocialErrorTypes.TripFull, SocialErrorTypes.TooManyRequests, SocialErrorTypes.JoinRequestGone }));
        await using var check = CreateContext();
        Assert.Equal(4, await check.Set<TripJoinRequest>().CountAsync(r => r.TripId == trip && r.Status == JoinRequestStatuses.Closed));
        Assert.Equal(1, await OutingSeed.JoinedCountAsync(check, trip));
        Assert.Equal(1, await check.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
    }

    // The owner list: friends first, then oldest; no tier column any more.
    [IntegrationFact]
    public async Task Owner_list_puts_friends_first()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var stranger = await OutingJoinKit.SeekerAsync(ctx);
        var friend = await OutingJoinKit.SeekerAsync(ctx);
        await FriendSeed.FriendsAsync(ctx, owner, [friend]);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner);
        await OutingSeed.JoinRequestAsync(ctx, trip, owner, stranger);
        await OutingSeed.JoinRequestAsync(ctx, trip, owner, friend);
        var kit = new OutingJoinKit(ctx);

        var page = await kit.Joins.ListAsync(owner, trip);
        Assert.True(page.Ok);
        Assert.Equal([friend, stranger], page.Value!.Items.Select(i => i.Person.UserId).ToList());
        Assert.True(page.Value.Items[0].IsFriend);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Joins.ListAsync(stranger, trip)).ErrorType);
    }

    // The expiry job closes waiting requests of an outing that no longer takes writes.
    [IntegrationFact]
    public async Task Expiry_job_closes_requests_of_a_locked_outing()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var asker = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner);
        var id = await OutingSeed.JoinRequestAsync(ctx, trip, owner, asker);
        await ctx.Trips.Where(t => t.Id == trip).ExecuteUpdateAsync(s => s.SetProperty(t => t.LockedAt, DateTime.UtcNow));

        await new OutingJoinExpiryJob(ctx).RunAsync(CancellationToken.None);
        Assert.Equal(JoinRequestStatuses.Closed, await ctx.Set<TripJoinRequest>().Where(r => r.Id == id).Select(r => r.Status).SingleAsync());
    }

    // SEC-13: a friend's join retried while the first one was still running reads joined under the lock, never 409.
    [IntegrationFact]
    public async Task Parallel_friend_joins_with_one_client_id_both_answer_joined()
    {
        Guid friend, trip;
        var body = Ask();
        await using (var ctx = CreateContext())
        {
            var owner = await OutingJoinKit.SeekerAsync(ctx);
            friend = await OutingJoinKit.SeekerAsync(ctx);
            await FriendSeed.FriendsAsync(ctx, owner, [friend]);
            trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.Friends);
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(async _ =>
        {
            await using var ctx = CreateContext();
            return await new OutingJoinKit(ctx).Joins.SendAsync(friend, trip, body);
        }));
        Assert.All(results, r => Assert.True(r.Ok ? r.Value!.State == OutingJoinStates.Joined : r.ErrorType == SocialErrorTypes.TooManyRequests, r.ErrorType));
        Assert.DoesNotContain(results, r => r.ErrorType == SocialErrorTypes.AlreadyMember);
        Assert.Contains(results, r => r.Ok);
        await using var check = CreateContext();
        Assert.Equal(1, await check.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
    }

    // VR1-13: five friends tap Join on the last seat of a friends outing at once: exactly one gets in.
    [IntegrationFact]
    public async Task Five_friends_in_parallel_on_the_last_seat_end_with_one_member()
    {
        Guid trip;
        var friends = new List<Guid>();
        await using (var ctx = CreateContext())
        {
            var owner = await OutingJoinKit.SeekerAsync(ctx);
            for (var i = 0; i < 5; i++) friends.Add(await OutingJoinKit.SeekerAsync(ctx));
            await FriendSeed.FriendsAsync(ctx, owner, friends);
            trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.Friends, seats: 1);
        }
        var results = await Task.WhenAll(friends.Select(async f =>
        {
            await using var ctx = CreateContext();
            return await new OutingJoinKit(ctx).Joins.SendAsync(f, trip, Ask());
        }));
        Assert.Equal(1, results.Count(r => r.Ok));
        Assert.All(results.Where(r => !r.Ok), r => Assert.Contains(r.ErrorType, new[] { SocialErrorTypes.TripFull, SocialErrorTypes.TooManyRequests }));
        await using var check = CreateContext();
        Assert.Equal(1, await OutingSeed.JoinedCountAsync(check, trip));
        Assert.Equal(1, await check.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
    }

    // VR1-13: the four join paths (friend join, owner accept, invite accept, link redeem) race for the last seat.
    [IntegrationFact]
    public async Task The_four_join_paths_on_the_last_seat_end_at_seats()
    {
        Guid owner, trip, friend, requester, invitee, guest, requestId, memberId;
        RedeemInviteRequest redeem;
        await using (var ctx = CreateContext())
        {
            owner = await OutingJoinKit.SeekerAsync(ctx);
            friend = await OutingJoinKit.SeekerAsync(ctx);
            requester = await OutingJoinKit.SeekerAsync(ctx);
            invitee = await OutingJoinKit.SeekerAsync(ctx);
            guest = await OutingJoinKit.SeekerAsync(ctx);
            var early = await OutingJoinKit.SeekerAsync(ctx);
            await FriendSeed.FriendsAsync(ctx, owner, [friend, invitee]);
            trip = await OutingJoinKit.OutingAsync(ctx, owner, OutingVisibilities.Friends, seats: 2);
            var code = await ctx.Trips.Where(t => t.Id == trip).Select(t => t.InviteCode).SingleAsync();
            var kit = new OutingJoinKit(ctx);
            Assert.True((await kit.Links.RedeemAsync(early, new RedeemInviteRequest { Code = code.ToString("N"), ClientRequestId = Guid.NewGuid() })).Ok);
            var invited = await kit.Invites.InviteAsync(trip, owner, [invitee]);
            memberId = invited.Value!.Results.Single().MemberId!.Value;
            requestId = await OutingSeed.JoinRequestAsync(ctx, trip, owner, requester, viaLink: true);
            redeem = new RedeemInviteRequest { Code = code.ToString("N"), ClientRequestId = Guid.NewGuid() };
        }

        async Task<bool> Run(Func<OutingJoinKit, Task<bool>> path)
        {
            await using var ctx = CreateContext();
            return await path(new OutingJoinKit(ctx));
        }
        var wins = await Task.WhenAll(
            Run(async k => (await k.Joins.SendAsync(friend, trip, Ask())).Ok),
            Run(async k => (await k.Joins.AcceptAsync(owner, requestId)).Ok),
            Run(async k => (await k.Invites.AcceptAsync(memberId, invitee)).Ok),
            Run(async k => (await k.Links.RedeemAsync(guest, redeem)).Ok));
        Assert.Equal(1, wins.Count(w => w));
        await using var check = CreateContext();
        Assert.Equal(2, await check.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
        Assert.Equal(2, await OutingSeed.JoinedCountAsync(check, trip));
    }

    // VR1-14 (R-M9 / R-M19): the hot gate and a full outing refuse BEFORE any lock. The trip row is held by another transaction:
    // a send that reached the lock would wait the 1 s lock_timeout; these answer at once with their own type.
    [IntegrationFact]
    public async Task A_full_outing_is_refused_before_any_lock()
    {
        Guid trip, late;
        await using (var ctx = CreateContext())
        {
            var owner = await OutingJoinKit.SeekerAsync(ctx);
            var first = await OutingJoinKit.SeekerAsync(ctx);
            late = await OutingJoinKit.SeekerAsync(ctx);
            trip = await OutingJoinKit.OutingAsync(ctx, owner, seats: 1);
            var kit = new OutingJoinKit(ctx);
            var sent = await kit.Joins.SendAsync(first, trip, Ask());
            Assert.True((await kit.Joins.AcceptAsync(owner, sent.Value!.RequestId!.Value)).Ok);
        }
        await using var holder = CreateContext();
        await using var tx = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Trips\" WHERE \"Id\" = {trip} FOR UPDATE");

        await using var ctx2 = CreateContext();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await new OutingJoinKit(ctx2).Joins.SendAsync(late, trip, Ask());
        Assert.Equal(SocialErrorTypes.TripFull, result.ErrorType);
        Assert.True(clock.ElapsedMilliseconds < 900, $"{clock.ElapsedMilliseconds} ms");
    }

    [IntegrationFact]
    public async Task The_hot_gate_refuses_with_429_before_any_lock()
    {
        Guid trip, me;
        await using (var ctx = CreateContext())
        {
            var owner = await OutingJoinKit.SeekerAsync(ctx);
            me = await OutingJoinKit.SeekerAsync(ctx);
            trip = await OutingJoinKit.OutingAsync(ctx, owner);
        }
        await using var holder = CreateContext();
        await using var tx = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Trips\" WHERE \"Id\" = {trip} FOR UPDATE");

        var gate = new RefusingLimiter(OutingRateLimits.JoinGate(trip).Key);
        await using var ctx2 = CreateContext();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await new OutingJoinKit(ctx2, limiter: gate).Joins.SendAsync(me, trip, Ask());
        Assert.Equal(SocialErrorTypes.TooManyRequests, result.ErrorType);
        Assert.True(clock.ElapsedMilliseconds < 900, $"{clock.ElapsedMilliseconds} ms");
        Assert.Equal(1, gate.Refused);
        Assert.False(await ctx2.Set<TripJoinRequest>().AnyAsync(r => r.TripId == trip));
    }

    // SEC-15 (T2): accept and decline of a request of another owner's outing answer the one 404 and leave the row Waiting.
    [IntegrationFact]
    public async Task Accept_and_decline_by_a_non_owner_are_404_and_change_nothing()
    {
        await using var ctx = CreateContext();
        var owner = await OutingJoinKit.SeekerAsync(ctx);
        var asker = await OutingJoinKit.SeekerAsync(ctx);
        var other = await OutingJoinKit.SeekerAsync(ctx);
        var trip = await OutingJoinKit.OutingAsync(ctx, owner);
        await OutingJoinKit.OutingAsync(ctx, other);
        var id = await OutingSeed.JoinRequestAsync(ctx, trip, owner, asker);
        var kit = new OutingJoinKit(ctx);

        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Joins.AcceptAsync(other, id)).ErrorType);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Joins.DeclineAsync(other, id)).ErrorType);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Joins.AcceptAsync(asker, id)).ErrorType);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await kit.Joins.AcceptAsync(owner, Guid.NewGuid())).ErrorType);
        await using var check = CreateContext();
        Assert.Equal(JoinRequestStatuses.Waiting, await check.Set<TripJoinRequest>().Where(r => r.Id == id).Select(r => r.Status).SingleAsync());
        Assert.Equal(0, await check.Trips.Where(t => t.Id == trip).Select(t => (int)t.MemberCount).SingleAsync());
        // The owner's own decided request still reads "no longer waiting".
        Assert.True((await kit.Joins.DeclineAsync(owner, id)).Ok);
        Assert.Equal(SocialErrorTypes.JoinRequestGone, (await kit.Joins.AcceptAsync(owner, id)).ErrorType);
    }
}

// Refuses one key (the hot gate under test) and lets every other limit through.
internal sealed class RefusingLimiter(string refusedKey) : RentNearBy.Core.Interfaces.IRateLimitService
{
    private readonly RentNearBy.Infrastructure.Services.InMemoryRateLimitService _inner = new();

    public int Refused { get; private set; }

    public Task<RentNearBy.Core.Interfaces.RateLimitResult> CheckAsync(string key, int maxAttempts, TimeSpan window, int permits = 1)
    {
        if (key != refusedKey) return _inner.CheckAsync(key, maxAttempts, window, permits);
        Refused++;
        return Task.FromResult(new RentNearBy.Core.Interfaces.RateLimitResult(false, 0, window));
    }

    public Task ReleaseAsync(string key, string token) => _inner.ReleaseAsync(key, token);
}
