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
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// I-28/I-31: Home "Your updates" counts in social me (invites, joinRequests). Needs RENTNEARBY_TEST_DB (PostGIS); skipped without it.
public class HomeUpdateCountsIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static SocialProfileService Profiles(ApplicationDbContext ctx) => new RentNearBy.Tests.Friends.ProfileKit(ctx).Service;



    private async Task<Guid> SeekerAsync()
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id);
        return id;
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

    // Rewritten on OutingSeed: the invites count reads live Invited rows of a writable outing only.
    [IntegrationFact]
    public async Task Invites_count_only_live_invites_of_a_writable_outing()
    {
        var owner = await SeekerAsync();
        var invitee = await SeekerAsync();
        Guid live, locked, expired;
        await using (var ctx = CreateContext())
        {
            live = await OutingSeed.PlanAsync(ctx, owner);
            locked = await OutingSeed.PlanAsync(ctx, owner);
            expired = await OutingSeed.PlanAsync(ctx, owner);
            foreach (var t in new[] { live, locked, expired }) // batch-loop: seed rows only
                await BuddySeed.MembersAsync(ctx, t, owner, [invitee], TripMemberStatuses.Invited);
            await ctx.Trips.Where(t => t.Id == locked).ExecuteUpdateAsync(s => s.SetProperty(t => t.LockedAt, DateTime.UtcNow));
            await ctx.Set<TripMember>().Where(m => m.TripId == expired && m.UserId == invitee)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.InviteExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        }

        Assert.Equal(1, (await CountsAsync(invitee)).Invites);
        Assert.Equal(0, (await CountsAsync(owner)).Invites);
    }

    // Rewritten on OutingSeed: the owner's join requests count reads Waiting rows only and leaves out a blocked requester.
    [IntegrationFact]
    public async Task Join_requests_count_waiting_requests_and_leave_out_a_blocked_requester()
    {
        var owner = await SeekerAsync();
        var waiting = await SeekerAsync();
        var declined = await SeekerAsync();
        var blocked = await SeekerAsync();
        await using (var ctx = CreateContext())
        {
            var trip = await OutingSeed.PlanAsync(ctx, owner);
            await OutingSeed.JoinRequestAsync(ctx, trip, owner, waiting);
            var no = await OutingSeed.JoinRequestAsync(ctx, trip, owner, declined);
            await OutingSeed.JoinRequestAsync(ctx, trip, owner, blocked);
            await ctx.Set<TripJoinRequest>().Where(r => r.Id == no)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, JoinRequestStatuses.Declined));
        }
        Assert.Equal(2, (await CountsAsync(owner)).JoinRequests);

        await BlockAsync(owner, blocked);
        Assert.Equal(1, (await CountsAsync(owner)).JoinRequests);
        Assert.Equal(0, (await CountsAsync(waiting)).JoinRequests);
    }

    // G7: the Profile Trips tile adds joined outings; the two counts are the "Joined" tab of /trips/mine per kind.
    [IntegrationFact]
    public async Task Joined_counts_read_active_outings_of_others_per_kind_and_never_my_own()
    {
        var owner = await SeekerAsync();
        var me = await SeekerAsync();
        var leaver = await SeekerAsync();
        await using (var ctx = CreateContext())
        {
            var planA = await OutingSeed.PlanAsync(ctx, owner);
            var planB = await OutingSeed.PlanAsync(ctx, owner);
            var done = await OutingSeed.PlanAsync(ctx, owner);
            var invitedOnly = await OutingSeed.PlanAsync(ctx, owner);
            var ev = await OutingSeed.EventAsync(ctx, owner);
            await OutingSeed.PlanAsync(ctx, me);
            foreach (var t in new[] { planA, planB, done, ev }) // batch-loop: seed rows only
                await BuddySeed.MembersAsync(ctx, t, owner, [me]);
            await BuddySeed.MembersAsync(ctx, invitedOnly, owner, [me], TripMemberStatuses.Invited);
            await BuddySeed.MembersAsync(ctx, planA, owner, [leaver], TripMemberStatuses.Left);
            await ctx.Trips.Where(t => t.Id == done).ExecuteUpdateAsync(s => s.SetProperty(t => t.State, RentNearBy.Core.Models.Outings.OutingStates.Completed));
        }

        var mine = await CountsAsync(me);
        Assert.Equal((2, 1), (mine.JoinedPlans, mine.JoinedEvents));
        var host = await CountsAsync(owner);
        Assert.Equal((0, 0), (host.JoinedPlans, host.JoinedEvents));
        var left = await CountsAsync(leaver);
        Assert.Equal((0, 0), (left.JoinedPlans, left.JoinedEvents));
    }
}

// No database: the count and the list share one statement, and the app reads camelCase names.
public class HomeUpdateCountsShapeTests
{

    // G7: both joined counts ride statement 3 of /social/me as one capped scan (no fourth statement, no per-outing query).
    [Fact]
    public void Joined_counts_are_one_bounded_scan_inside_statement_three()
    {
        var sql = SocialProfileService.MeCountsSql;
        Assert.Single(Regex.Matches(sql, @"FROM ""TripMembers"" m JOIN ""Trips"" t ON t\.""Id"" = m\.""TripId""\s+WHERE m\.""UserId"" = @me AND m\.""Status"" = 'Joined' AND t\.""State"" = 'A'\s+LIMIT 100"));
        Assert.Contains("AS \"JoinedPlans\"", sql);
        Assert.Contains("AS \"JoinedEvents\"", sql);
        var json = JsonSerializer.Serialize(new SocialMeCountsDto { JoinedPlans = 2, JoinedEvents = 1 }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"joinedPlans\":2", json);
        Assert.Contains("\"joinedEvents\":1", json);
    }

    [Fact]
    public void Trip_invites_scope_name() => Assert.Equal("tripInvites", SocialLiveScopes.TripInvites);
}
