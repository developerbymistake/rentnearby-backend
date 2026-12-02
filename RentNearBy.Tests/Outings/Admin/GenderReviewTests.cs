using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.AdminOps;

// Reason WrongGender: the owner of a gender-limited outing marks a member (also one he removed or who left) or a requester
// (also one he declined, or whose request closed) at once; two distinct Joined
// members of that outing are needed otherwise; one member alone, or an Anyone outing, never marks. Needs RENTNEARBY_TEST_DB.
public class GenderReviewTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed record Group(Guid Trip, Guid Owner, Guid Target, Guid MemberA, Guid MemberB);

    private async Task<Group> SeedAsync(string joinGender)
    {
        await using var ctx = CreateContext();
        await ReportAccessTests.ReasonsAsync(ctx);
        var u = await BuddySeed.UsersAsync(ctx, 4);
        foreach (var id in u) await SocialSeed.ProfileAsync(ctx, id, SocialGenders.Female);
        var trip = await FeedKit.PlanAsync(ctx, u[0], FeedKit.NewCity(), joinGender: joinGender);
        await BuddySeed.MembersAsync(ctx, trip, u[0], [u[1], u[2], u[3]]);
        return new Group(trip, u[0], u[1], u[2], u[3]);
    }

    // A person report row as UserReportService files it (ListingType User, ListingId = the person).
    private static async Task PersonReportAsync(ApplicationDbContext ctx, Guid reporter, Guid target)
    {
        ctx.ListingReports.Add(new ListingReport
        {
            Id = Guid.NewGuid(), ListingId = target, ListingType = "User", ReporterUserId = reporter, ReportedUserId = target,
            ReasonId = SocialReportReasons.WrongGenderId, Status = "Pending", CreatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    private static Task<DateTime?> ReviewAsync(ApplicationDbContext ctx, Guid user)
        => ctx.Set<UserProfile>().Where(p => p.UserId == user).Select(p => p.GenderReviewAt).SingleAsync();

    [IntegrationFact]
    public async Task The_owner_of_a_women_only_outing_marks_a_member_at_once()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        await PersonReportAsync(ctx, g.Owner, g.Target);
        Assert.True(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.Owner, g.Target));
        Assert.NotNull(await ReviewAsync(ctx, g.Target));
    }

    [IntegrationFact]
    public async Task The_owner_marks_a_requester_too()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        var requester = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, requester, SocialGenders.Female);
        await OutingSeed.JoinRequestAsync(ctx, g.Trip, g.Owner, requester);
        Assert.True(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.Owner, requester));
    }

    [IntegrationFact]
    public async Task The_owner_removes_a_member_then_reports_and_the_mark_is_set()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        await ctx.Set<TripMember>().Where(m => m.TripId == g.Trip && m.UserId == g.Target)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, TripMemberStatuses.Removed).SetProperty(m => m.EndedAt, DateTime.UtcNow));
        await PersonReportAsync(ctx, g.Owner, g.Target);
        Assert.True(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.Owner, g.Target));
        Assert.NotNull(await ReviewAsync(ctx, g.Target));
    }

    // The person report route (UserReportService): the owner removes the member first, then reports WrongGender.
    [IntegrationFact]
    public async Task A_person_report_by_the_owner_after_the_remove_sets_the_mark()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        await ctx.Set<TripMember>().Where(m => m.TripId == g.Trip && m.UserId == g.Target)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, TripMemberStatuses.Removed).SetProperty(m => m.EndedAt, DateTime.UtcNow));
        await new RentNearBy.Tests.Friends.FriendKit(ctx).Reports.ReportAsync(g.Owner, g.Target, SocialReportReasons.WrongGenderId, null, null);
        Assert.NotNull(await ReviewAsync(ctx, g.Target));
    }

    [IntegrationFact]
    public async Task A_person_report_by_the_owner_about_a_member_who_left_sets_the_mark_and_a_stranger_report_does_not()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        await ctx.Set<TripMember>().Where(m => m.TripId == g.Trip && m.UserId == g.Target)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, TripMemberStatuses.Left).SetProperty(m => m.EndedAt, DateTime.UtcNow));
        var stranger = (await BuddySeed.UsersAsync(ctx, 1))[0];
        var kit = new RentNearBy.Tests.Friends.FriendKit(ctx);
        await kit.Reports.ReportAsync(stranger, g.Target, SocialReportReasons.WrongGenderId, null, null);
        Assert.Null(await ReviewAsync(ctx, g.Target));
        await kit.Reports.ReportAsync(g.Owner, g.Target, SocialReportReasons.WrongGenderId, null, null);
        Assert.NotNull(await ReviewAsync(ctx, g.Target));
    }

    // SEC2-2: the owner declines the join request (no member row ever exists), then reports the person with WrongGender.
    [IntegrationFact]
    public async Task A_person_report_by_the_owner_after_he_declined_the_request_sets_the_mark()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        var requester = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, requester, SocialGenders.Female);
        var request = await OutingSeed.JoinRequestAsync(ctx, g.Trip, g.Owner, requester);
        await ctx.Set<TripJoinRequest>().Where(r => r.Id == request)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, JoinRequestStatuses.Declined).SetProperty(r => r.EndedAt, DateTime.UtcNow));
        await new RentNearBy.Tests.Friends.FriendKit(ctx).Reports.ReportAsync(g.Owner, requester, SocialReportReasons.WrongGenderId, null, null);
        Assert.NotNull(await ReviewAsync(ctx, requester));
    }

    [IntegrationFact]
    public async Task A_person_report_by_the_owner_marks_a_waiting_or_closed_requester_and_never_a_stranger()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        var u = await BuddySeed.UsersAsync(ctx, 3);
        foreach (var id in u) await SocialSeed.ProfileAsync(ctx, id, SocialGenders.Female);
        await OutingSeed.JoinRequestAsync(ctx, g.Trip, g.Owner, u[0]);
        var closed = await OutingSeed.JoinRequestAsync(ctx, g.Trip, g.Owner, u[1]);
        await ctx.Set<TripJoinRequest>().Where(r => r.Id == closed)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, JoinRequestStatuses.Closed).SetProperty(r => r.EndedAt, DateTime.UtcNow));
        var kit = new RentNearBy.Tests.Friends.FriendKit(ctx);
        foreach (var id in u) await kit.Reports.ReportAsync(g.Owner, id, SocialReportReasons.WrongGenderId, null, null);
        Assert.NotNull(await ReviewAsync(ctx, u[0]));
        Assert.NotNull(await ReviewAsync(ctx, u[1]));
        Assert.Null(await ReviewAsync(ctx, u[2]));
    }

    // One fragment: the person report cannot drift from the plan / chat report again.
    [Fact]
    public void Both_report_routes_use_the_one_owner_arm()
    {
        var person = RentNearBy.Infrastructure.Services.Buddy.Be1.UserReportService.GenderReviewSql;
        Assert.Contains(SocialReportService.WrongGenderOwnerArm, person);
        Assert.Contains(SocialReportService.WrongGenderOwnerArm, SocialReportService.WrongGenderSql);
        Assert.Contains("m.\"Status\" IN ('Joined', 'Left', 'Removed')", person);
        Assert.Contains("r.\"Status\" IN ('Waiting', 'Declined', 'Closed')", person);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(person, "FROM \"TripJoinRequests\"").Count);
    }

    [IntegrationFact]
    public async Task A_member_who_left_is_still_marked_by_the_owner()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        await ctx.Set<TripMember>().Where(m => m.TripId == g.Trip && m.UserId == g.Target)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, TripMemberStatuses.Left).SetProperty(m => m.EndedAt, DateTime.UtcNow));
        Assert.True(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.Owner, g.Target));
    }

    [IntegrationFact]
    public async Task The_owner_declines_a_request_then_reports_and_the_mark_is_set()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        var requester = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, requester, SocialGenders.Female);
        var request = await OutingSeed.JoinRequestAsync(ctx, g.Trip, g.Owner, requester);
        await ctx.Set<TripJoinRequest>().Where(r => r.Id == request)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, JoinRequestStatuses.Declined).SetProperty(r => r.EndedAt, DateTime.UtcNow));
        await PersonReportAsync(ctx, g.Owner, requester);
        Assert.True(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.Owner, requester));
        Assert.NotNull(await ReviewAsync(ctx, requester));
    }

    [IntegrationFact]
    public async Task A_closed_request_is_still_marked_by_the_owner()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        var requester = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, requester, SocialGenders.Female);
        var request = await OutingSeed.JoinRequestAsync(ctx, g.Trip, g.Owner, requester);
        await ctx.Set<TripJoinRequest>().Where(r => r.Id == request)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, JoinRequestStatuses.Closed).SetProperty(r => r.EndedAt, DateTime.UtcNow));
        Assert.True(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.Owner, requester));
    }

    [IntegrationFact]
    public async Task A_stranger_with_no_member_or_request_row_is_not_marked_by_the_owner()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        var stranger = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, stranger, SocialGenders.Female);
        Assert.False(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.Owner, stranger));
        Assert.Null(await ReviewAsync(ctx, stranger));
    }

    [IntegrationFact]
    public async Task One_member_is_not_enough_two_distinct_members_are()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        var reports = AdminKit.Reports(ctx);
        await PersonReportAsync(ctx, g.MemberA, g.Target);
        Assert.False(await reports.ApplyWrongGenderAsync(g.MemberA, g.Target));
        Assert.Null(await ReviewAsync(ctx, g.Target));
        await PersonReportAsync(ctx, g.MemberB, g.Target);
        Assert.True(await reports.ApplyWrongGenderAsync(g.MemberB, g.Target));
        Assert.NotNull(await ReviewAsync(ctx, g.Target));
    }

    [IntegrationFact]
    public async Task An_anyone_outing_never_marks()
    {
        var g = await SeedAsync(JoinGenders.Anyone);
        await using var ctx = CreateContext();
        await PersonReportAsync(ctx, g.MemberA, g.Target);
        await PersonReportAsync(ctx, g.MemberB, g.Target);
        Assert.False(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.Owner, g.Target));
        Assert.False(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.MemberB, g.Target));
        Assert.Null(await ReviewAsync(ctx, g.Target));
    }

    [IntegrationFact]
    public async Task A_mark_is_set_once()
    {
        var g = await SeedAsync(JoinGenders.Women);
        await using var ctx = CreateContext();
        Assert.True(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.Owner, g.Target));
        Assert.False(await AdminKit.Reports(ctx).ApplyWrongGenderAsync(g.Owner, g.Target));
    }

    [Fact]
    public void The_rule_counts_distinct_reporters_on_a_live_gender_limited_outing()
    {
        Assert.Contains("count(DISTINCT lr.\"ReporterUserId\")", SocialReportService.WrongGenderSql);
        Assert.Contains("\"GenderReviewAt\" IS NULL", SocialReportService.WrongGenderSql);
        Assert.Contains("<> 'A'", SocialReportService.WrongGenderSql);
    }

    [Fact]
    public void The_owner_arm_covers_removed_left_members_and_declined_closed_requests()
    {
        Assert.Contains("m.\"Status\" IN ('Joined', 'Left', 'Removed')", SocialReportService.WrongGenderSql);
        Assert.Contains("r.\"Status\" IN ('Waiting', 'Declined', 'Closed')", SocialReportService.WrongGenderSql);
    }
}
