using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Buddy.Be3;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// I-28/I-31: Home "Your updates" counts in social me (tripInvites, joinRequests) and the live hints that
// refresh them. Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it.
public class HomeUpdateCountsIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialProfileService Profiles(ApplicationDbContext ctx)
        => new(ctx, SocialTestSeams.Limits(10), new PublicTripReader(ctx, TimeProvider.System), SocialTestSeams.AfterCommit(ctx),
            TimeProvider.System, NullLogger<SocialProfileService>.Instance);

    private static PublicTripService Posts(ApplicationDbContext ctx) =>
        new(ctx, new UnitOfWork(ctx), new FakeCityCatalog(), SocialTestSeams.Limits(10, plus: true), new PublicTripReader(ctx, TimeProvider.System),
            SocialTestSeams.AfterCommit(ctx), new NoticeWriter(ctx), TimeProvider.System, NullLogger<PublicTripService>.Instance);

    private static JoinRequestService Joins(ApplicationDbContext ctx, RecordingLiveHints hints)
    {
        var ac = SocialTestSeams.AfterCommit(ctx);
        return new JoinRequestService(ctx, SocialTestSeams.Limits(10), new NoticeWriter(ctx), hints,
            SocialTestSeams.GroupChat(ctx, ac), new PublicTripReader(ctx, TimeProvider.System), ac, TimeProvider.System,
            NullLogger<JoinRequestService>.Instance);
    }

    private static TripInviteService Invites(ApplicationDbContext ctx, RecordingLiveHints hints)
    {
        var ac = SocialTestSeams.AfterCommit(ctx);
        return new TripInviteService(ctx, new NoticeWriter(ctx), hints, TimeProvider.System, NullLogger<TripInviteService>.Instance,
            SocialTestSeams.Limits(TripLimits.MaxTripsPerUser), SocialTestSeams.GroupChat(ctx, ac), ac);
    }

    private async Task<Guid> SeekerAsync()
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id);
        return id;
    }

    private async Task<Guid> PostAsync(Guid owner)
    {
        await using var ctx = CreateContext();
        var created = await Posts(ctx).CreateAsync(owner, new CreatePublicTripRequest
        {
            ClientTripId = Guid.NewGuid(), CityKeys = [FakeCityCatalog.Nainital], WhenKind = SocialRules.WhenKindWithin,
            WithinMonths = 2, Days = 3, JoinGender = JoinGenders.Anyone, Seats = 4, Text = "Easy hill walks and good food.",
        });
        Assert.True(created.Ok, created.ErrorType);
        return created.Value!.TripId;
    }

    private async Task AskAsync(Guid trip, Guid owner, Guid requester, string status = JoinRequestStatuses.Waiting)
    {
        await using var ctx = CreateContext();
        ctx.Set<TripJoinRequest>().Add(new TripJoinRequest
        {
            Id = Guid.NewGuid(), TripId = trip, OwnerUserId = owner, RequesterId = requester, ClientRequestId = Guid.NewGuid(),
            Tier = 2, Status = status, CreatedAt = DateTime.UtcNow,
            EndedAt = status == JoinRequestStatuses.Waiting ? null : DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task BlockAsync(Guid blocker, Guid blocked)
    {
        await using var ctx = CreateContext();
        ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = blocker, BlockedId = blocked, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
    }

    private async Task<SocialMeCountsDto> CountsAsync(Guid me)
    {
        await using var ctx = CreateContext();
        return (await Profiles(ctx).GetMeAsync(me)).Counts;
    }

    [IntegrationFact]
    public async Task Trip_invites_count_only_the_waiting_invites_the_shared_list_shows()
    {
        var me = await SeekerAsync();
        var owners = new List<Guid>();
        for (var i = 0; i < 6; i++) owners.Add(await SeekerAsync()); // batch-loop: test seed
        await using (var ctx = CreateContext())
        {
            foreach (var o in owners)
            {
                var trip = await BuddySeed.TripAsync(ctx, o);
                await BuddySeed.MembersAsync(ctx, trip, o, [me], o == owners[3] ? TripMemberStatuses.Declined : TripMemberStatuses.Invited);
            }
            await ctx.Set<TripMember>().Where(m => m.UserId == me && m.InvitedByUserId == owners[2])
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.InviteExpiresAt, DateTime.UtcNow.AddMinutes(-1)));   // expired
            await ctx.Users.Where(u => u.Id == owners[5]).ExecuteUpdateAsync(s => s.SetProperty(u => u.RoleId, UserRoles.TaxiDriverId));
        }
        await BlockAsync(me, owners[4]);

        Assert.Equal(2, (await CountsAsync(me)).TripInvites);
        await using var list = CreateContext();
        var shared = await new TripSharedListReader(list, new TripMoneyCards(list, new TripLedger(list, NullLogger<TripLedger>.Instance)), TimeProvider.System)
            .GetAsync(me, SharedListStates.Upcoming, null, 20);
        Assert.Equal(2, shared.Invites.Count);
    }

    [IntegrationFact]
    public async Task Join_requests_count_waiting_requests_on_my_live_posts()
    {
        var me = await SeekerAsync();
        var a = await SeekerAsync();
        var b = await SeekerAsync();
        var c = await SeekerAsync();
        var postOne = await PostAsync(me);
        await AskAsync(postOne, me, a);
        await AskAsync(postOne, me, b);
        // Not counted: a declined and a cancelled one, a blocked requester, a request on a trip that is not a live post.
        await AskAsync(postOne, me, await SeekerAsync(), JoinRequestStatuses.Declined);
        await AskAsync(postOne, me, await SeekerAsync(), JoinRequestStatuses.Cancelled);
        var blocked = await SeekerAsync();
        await AskAsync(postOne, me, blocked);
        await BlockAsync(blocked, me);
        Guid privateTrip;
        await using (var ctx = CreateContext()) privateTrip = await BuddySeed.TripAsync(ctx, me);
        await AskAsync(privateTrip, me, c);

        var one = await CountsAsync(me);
        Assert.Equal(2, one.JoinRequests);

        var postTwo = await PostAsync(me);
        await AskAsync(postTwo, me, c);
        var two = await CountsAsync(me);
        Assert.Equal(3, two.JoinRequests);

        var none = await CountsAsync(a);
        Assert.Equal(0, none.JoinRequests);
    }

    [IntegrationFact]
    public async Task Invite_cancel_and_decline_tell_the_invitee_to_refresh_trip_invites()
    {
        var owner = await SeekerAsync();
        var x = await SeekerAsync();
        var y = await SeekerAsync();
        Guid trip;
        await using (var ctx = CreateContext())
        {
            trip = await BuddySeed.TripAsync(ctx, owner);
            await BuddySeed.BuddiesAsync(ctx, owner, [x, y]);
        }

        var hints = new RecordingLiveHints();
        Guid yMember;
        await using (var ctx = CreateContext())
        {
            var sent = await Invites(ctx, hints).InviteAsync(trip, owner, [x, y]);
            Assert.True(sent.Ok, sent.ErrorType);
            yMember = sent.Value!.Results.Single(r => r.UserId == y).MemberId!.Value;
        }
        Assert.Contains(hints.SocialChanged, h => h.Scope == SocialLiveScopes.TripInvites && h.UserIds.Contains(x) && h.UserIds.Contains(y));
        Assert.Equal(1, (await CountsAsync(x)).TripInvites);

        hints.SocialChanged.Clear();
        await using (var ctx = CreateContext()) Assert.True((await Invites(ctx, hints).CancelAsync(trip, owner, x)).Ok);
        Assert.Contains(hints.SocialChanged, h => h.Scope == SocialLiveScopes.TripInvites && h.UserIds.SequenceEqual([x]));
        Assert.Equal(0, (await CountsAsync(x)).TripInvites);

        hints.SocialChanged.Clear();
        await using (var ctx = CreateContext()) Assert.True((await Invites(ctx, hints).CancelAsync(trip, owner, x)).Ok);
        Assert.Empty(hints.SocialChanged);                                    // nothing changed: no hint

        await using (var ctx = CreateContext()) Assert.True((await Invites(ctx, hints).DeclineAsync(yMember, y)).Ok);
        Assert.Contains(hints.SocialChanged, h => h.Scope == SocialLiveScopes.TripInvites && h.UserIds.SequenceEqual([y]));
        Assert.Equal(0, (await CountsAsync(y)).TripInvites);
    }

    [IntegrationFact]
    public async Task Invite_accept_tells_the_invitee_to_refresh_trip_invites()
    {
        var owner = await SeekerAsync();
        var x = await SeekerAsync();
        Guid trip;
        await using (var ctx = CreateContext())
        {
            trip = await BuddySeed.TripAsync(ctx, owner);
            await BuddySeed.BuddiesAsync(ctx, owner, [x]);
        }

        var hints = new RecordingLiveHints();
        Guid member;
        await using (var ctx = CreateContext())
        {
            var sent = await Invites(ctx, hints).InviteAsync(trip, owner, [x]);
            Assert.True(sent.Ok, sent.ErrorType);
            member = sent.Value!.Results.Single(r => r.UserId == x).MemberId!.Value;
        }
        Assert.Equal(1, (await CountsAsync(x)).TripInvites);

        hints.SocialChanged.Clear();
        await using (var ctx = CreateContext())
        {
            var joined = await Invites(ctx, hints).AcceptAsync(member, x);
            Assert.True(joined.Ok, joined.ErrorType);
        }
        Assert.Contains(hints.SocialChanged, h => h.Scope == SocialLiveScopes.TripInvites && h.UserIds.SequenceEqual([x]));
        Assert.Equal(0, (await CountsAsync(x)).TripInvites);
    }

    [IntegrationFact]
    public async Task Join_decline_tells_the_owner_and_the_requester()
    {
        var owner = await SeekerAsync();
        var me = await SeekerAsync();
        var trip = await PostAsync(owner);
        await AskAsync(trip, owner, me);
        Guid requestId;
        await using (var ctx = CreateContext())
            requestId = await ctx.Set<TripJoinRequest>().Where(r => r.TripId == trip && r.RequesterId == me).Select(r => r.Id).SingleAsync();
        Assert.Equal(1, (await CountsAsync(owner)).JoinRequests);

        var hints = new RecordingLiveHints();
        await using (var ctx = CreateContext()) Assert.True((await Joins(ctx, hints).DeclineAsync(owner, requestId)).Ok);
        Assert.Contains(hints.SocialChanged, h => h.Scope == SocialLiveScopes.MyJoinRequests && h.UserIds.Contains(me));
        Assert.Contains(hints.SocialChanged, h => h.Scope == SocialLiveScopes.JoinRequests && h.UserIds.SequenceEqual([owner]));
        Assert.Equal(0, (await CountsAsync(owner)).JoinRequests);
    }
}

// No database: the count and the list share one statement, and the app reads camelCase names.
public class HomeUpdateCountsShapeTests
{
    [Fact]
    public void Invite_count_and_invite_list_share_one_where()
    {
        Assert.Contains(TripSharedListReader.InvitesWaitingFromSql, TripSharedListReader.InvitesSql);
        Assert.Contains(TripSharedListReader.InvitesWaitingFromSql, SocialProfileService.HomeUpdatesSql);
        Assert.DoesNotContain("LooksWaiting", SocialProfileService.HomeUpdatesSql);
        Assert.DoesNotContain("array_agg", SocialProfileService.HomeUpdatesSql);
        Assert.DoesNotContain("IncomingJoinTrip", SocialProfileService.HomeUpdatesSql);
        Assert.DoesNotContain("min(", SocialProfileService.HomeUpdatesSql);
        Assert.Contains(PublicTripReader.LivePost("t"), SocialProfileService.HomeUpdatesSql);
    }

    [Fact]
    public void Counts_serialize_with_camel_case_names()
    {
        var json = JsonSerializer.Serialize(new SocialMeCountsDto { TripInvites = 2, JoinRequests = 1 },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"tripInvites\":2", json);
        Assert.Contains("\"joinRequests\":1", json);
        Assert.DoesNotContain("joinRequestsTripId", json);
    }

    [Fact]
    public void Home_updates_sql_aliases_match_the_row_properties()
    {
        var outer = SocialProfileService.HomeUpdatesSql.Split("FROM (")[0];
        var selected = Regex.Matches(outer, @"(?:AS |j\.)""(\w+)""").Select(m => m.Groups[1].Value).ToHashSet();
        var props = typeof(SocialProfileService.HomeUpdatesRow).GetProperties().Select(p => p.Name).ToHashSet();
        Assert.True(props.SetEquals(selected), $"select [{string.Join(",", selected)}] vs row [{string.Join(",", props)}]");
        Assert.Contains(@"count(*)::int AS ""IncomingJoinRequests""", SocialProfileService.HomeUpdatesSql);
    }

    [Fact]
    public void Trip_invites_scope_name() => Assert.Equal("tripInvites", SocialLiveScopes.TripInvites);
}
