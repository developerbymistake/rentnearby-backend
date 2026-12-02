using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Friends;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.AdminOps;

// POST /social/reports on a plan or event: only someone who can see it may report it (IOutingAccess), never its owner; a
// friends outing for a friend yes, for a non-friend 404; private for a stranger 404; the row is typed Plan or Event by the
// server; the durable per-reporter cap. Needs RENTNEARBY_TEST_DB.
public class ReportAccessTests(TestDatabase db) : IntegrationTestBase(db)
{
    public static readonly Guid RudeReason = Guid.Parse("c2000000-0000-0000-0000-000000000008");

    public static async Task ReasonsAsync(RentNearBy.Infrastructure.Data.ApplicationDbContext ctx)
    {
        if (!await ctx.ReportReasons.AnyAsync(r => r.Id == RudeReason))
            ctx.ReportReasons.Add(new ReportReason { Id = RudeReason, Scope = ReportScopes.User, Name = "Rude or unsafe", SortOrder = 8, CreatedAt = DateTime.UtcNow });
        if (!await ctx.ReportReasons.AnyAsync(r => r.Id == SocialReportReasons.WrongGenderId))
            ctx.ReportReasons.Add(new ReportReason
            {
                Id = SocialReportReasons.WrongGenderId, Scope = ReportScopes.User, Name = SocialReportReasons.WrongGenderName, SortOrder = 11,
                CreatedAt = DateTime.UtcNow,
            });
        try
        {
            await ctx.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            ctx.ChangeTracker.Clear();
        }
    }

    private static SocialReportRequest Report(Guid trip, string scope = SocialReportTypes.Plan, Guid? reason = null)
        => new() { Scope = scope, TripId = trip, ReasonId = reason ?? RudeReason, Note = "Asks for money" };

    private async Task<(Guid Owner, Guid Viewer)> PeopleAsync()
    {
        await using var ctx = CreateContext();
        await ReasonsAsync(ctx);
        var u = await BuddySeed.UsersAsync(ctx, 2);
        await SocialSeed.ProfileAsync(ctx, u[0], SocialGenders.Female);
        await SocialSeed.ProfileAsync(ctx, u[1]);
        return (u[0], u[1]);
    }

    [IntegrationFact]
    public async Task A_visitor_reports_a_public_plan_and_the_row_is_typed_by_the_server()
    {
        var (owner, viewer) = await PeopleAsync();
        await using var ctx = CreateContext();
        var trip = await FeedKit.EventAsync(ctx, owner, FeedKit.NewCity());
        var result = await AdminKit.Reports(ctx).ReportAsync(viewer, Report(trip, SocialReportTypes.Plan));
        Assert.True(result.Ok);
        var row = await ctx.ListingReports.SingleAsync(r => r.ListingId == trip && r.ReporterUserId == viewer);
        Assert.Equal(SocialReportTypes.Event, row.ListingType);
        Assert.Equal(owner, row.ReportedUserId);
    }

    [IntegrationFact]
    public async Task The_owner_cannot_report_his_own_outing()
    {
        var (owner, _) = await PeopleAsync();
        await using var ctx = CreateContext();
        var trip = await FeedKit.PlanAsync(ctx, owner, FeedKit.NewCity());
        Assert.Equal(SocialErrorTypes.TripNotFound, (await AdminKit.Reports(ctx).ReportAsync(owner, Report(trip))).ErrorType);
    }

    [IntegrationFact]
    public async Task Friends_outing_friend_yes_non_friend_not_found()
    {
        var (owner, viewer) = await PeopleAsync();
        await using var ctx = CreateContext();
        var stranger = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await FriendSeed.FriendsAsync(ctx, owner, [viewer]);
        var trip = await FeedKit.PlanAsync(ctx, owner, FeedKit.NewCity(), OutingVisibilities.Friends);
        Assert.True((await AdminKit.Reports(ctx).ReportAsync(viewer, Report(trip))).Ok);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await AdminKit.Reports(ctx).ReportAsync(stranger, Report(trip))).ErrorType);
        Assert.False(await ctx.ListingReports.AnyAsync(r => r.ListingId == trip && r.ReporterUserId == stranger));
    }

    [IntegrationFact]
    public async Task Private_outing_for_a_stranger_and_a_blocked_viewer_is_not_found()
    {
        var (owner, viewer) = await PeopleAsync();
        await using var ctx = CreateContext();
        var hidden = await FeedKit.PlanAsync(ctx, owner, FeedKit.NewCity(), OutingVisibilities.InviteOnly);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await AdminKit.Reports(ctx).ReportAsync(viewer, Report(hidden))).ErrorType);
        var open = await FeedKit.PlanAsync(ctx, owner, FeedKit.NewCity());
        await FeedKit.BlockAsync(ctx, owner, viewer);
        Assert.Equal(SocialErrorTypes.TripNotFound, (await AdminKit.Reports(ctx).ReportAsync(viewer, Report(open))).ErrorType);
    }

    [IntegrationFact]
    public async Task A_repeat_answers_the_same_and_files_one_row()
    {
        var (owner, viewer) = await PeopleAsync();
        await using var ctx = CreateContext();
        var trip = await FeedKit.PlanAsync(ctx, owner, FeedKit.NewCity());
        Assert.True((await AdminKit.Reports(ctx).ReportAsync(viewer, Report(trip))).Ok);
        Assert.True((await AdminKit.Reports(ctx).ReportAsync(viewer, Report(trip))).Ok);
        Assert.Equal(1, await ctx.ListingReports.CountAsync(r => r.ListingId == trip && r.ReporterUserId == viewer));
    }

    [IntegrationFact]
    public async Task The_daily_cap_is_counted_in_sql()
    {
        var (owner, viewer) = await PeopleAsync();
        await using var ctx = CreateContext();
        for (var i = 0; i < OutingLimits.ReportsPerDay; i++)
        {
            var trip = await FeedKit.PlanAsync(ctx, owner, FeedKit.NewCity());
            Assert.True((await AdminKit.Reports(ctx).ReportAsync(viewer, Report(trip))).Ok);
        }
        var last = await FeedKit.PlanAsync(ctx, owner, FeedKit.NewCity());
        Assert.Equal(SocialErrorTypes.TooManyRequests, (await AdminKit.Reports(ctx).ReportAsync(viewer, Report(last))).ErrorType);
        Assert.False(await ctx.ListingReports.AnyAsync(r => r.ListingId == last));
    }

    [IntegrationFact]
    public async Task An_unknown_scope_is_invalid()
    {
        var (_, viewer) = await PeopleAsync();
        await using var ctx = CreateContext();
        var result = await AdminKit.Reports(ctx).ReportAsync(viewer, new SocialReportRequest { Scope = "TripPost", TripId = Guid.NewGuid(), ReasonId = RudeReason });
        Assert.Equal(SocialErrorTypes.InvalidPlan, result.ErrorType);
    }

    [IntegrationFact]
    public async Task The_admin_trip_post_block_carries_the_three_visibility_wire_values()
    {
        var (owner, _) = await PeopleAsync();
        await using var ctx = CreateContext();
        var reports = AdminKit.Reports(ctx);
        foreach (var (code, wire) in new[]
                 {
                     (OutingVisibilities.Public, "public"), (OutingVisibilities.Friends, "friends"), (OutingVisibilities.InviteOnly, "private"),
                 })
        {
            var trip = await FeedKit.PlanAsync(ctx, owner, FeedKit.NewCity(), visibility: code);
            var report = new RentNearBy.Core.Entities.ListingReport { Id = Guid.NewGuid(), ListingId = trip, ListingType = SocialReportTypes.Plan };
            var dto = new RentNearBy.Core.DTOs.Responses.AdminListingReportDto();
            await reports.EnrichAdminAsync([(report, dto)]);
            Assert.Equal(wire, dto.TripPost?.Visibility);
        }
    }

    [Fact]
    public void The_trip_post_block_has_visibility_and_no_is_public()
    {
        var props = typeof(ReportTripPostDto).GetProperties().Select(p => p.Name).ToList();
        Assert.Contains(nameof(ReportTripPostDto.Visibility), props);
        Assert.DoesNotContain("IsPublic", props);
        var json = System.Text.Json.JsonSerializer.Serialize(new ReportTripPostDto(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"visibility\":\"private\"", json);
        Assert.DoesNotContain("isPublic", json);
    }
}
