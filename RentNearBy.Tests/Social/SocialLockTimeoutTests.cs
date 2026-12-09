using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Outings.AdminOps;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// VR3-05 (R-M16): onboarding, rename and report wait at most 1 s for a lock and answer TooManyRequests (429, Retry-After 2 by
// the lock-timeout middleware), never the command timeout as a 500. The integration facts need RENTNEARBY_TEST_DB.
public class SocialLockTimeoutTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);

    private static SocialProfileService Profiles(ApplicationDbContext ctx) => new RentNearBy.Tests.Friends.ProfileKit(ctx).Service;

    private static SocialOnboardingRequest Onboarding() => new()
    {
        Gender = SocialGenders.Female, BirthMonth = 5, BirthYear = 1995, Interests = ["Mountains", "Treks", "Food"],
        Skills = ["Photographer", "Driver"], Languages = ["Hindi", "English"], About = "Hills over beaches. Chai at every stop.",
    };

    // The lock the plan pipeline holds on the account row (PlanSlotService.LockOwnerAsync).
    private static Task HoldUserRowAsync(ApplicationDbContext holder, Guid user)
        => holder.Database.ExecuteSqlRawAsync("""SELECT 1 FROM "Users" WHERE "Id" = {0} FOR NO KEY UPDATE""", user);

    [IntegrationFact]
    public async Task Onboarding_of_a_returning_phone_behind_a_held_account_row_answers_too_many_requests_and_stores_nothing()
    {
        Guid me;
        await using (var seed = CreateContext())
        {
            me = (await BuddySeed.UsersAsync(seed, 1))[0];
            await ProfileIntegrationTests.AddPhotosAsync(seed, me);
            var phone = await seed.Users.Where(u => u.Id == me).Select(u => u.PhoneNumber).SingleAsync();
            seed.DeletedAccountRecords.Add(new DeletedAccountRecord
            {
                Id = Guid.NewGuid(), OriginalUserId = Guid.NewGuid(), PhoneNumber = phone, AccountCreatedAt = DateTime.UtcNow.AddDays(-90),
                DeletedAt = DateTime.UtcNow.AddDays(-2), Gender = SocialGenders.Female, BirthMonth = 5, BirthYear = 1995,
            });
            await seed.SaveChangesAsync();
        }

        await using (var holder = CreateContext())
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            await HoldUserRowAsync(holder, me);
            await using var ctx = CreateContext();
            var watch = Stopwatch.StartNew();
            var result = await Profiles(ctx).OnboardAsync(me, Onboarding());
            Assert.Equal(SocialErrorTypes.TooManyRequests, result.ErrorType);
            Assert.Equal(429, SocialErrorTypes.StatusOf(result.ErrorType!));
            Assert.True(watch.Elapsed < MaxWait, $"waited {watch.Elapsed}");
        }

        await using (var check = CreateContext())
            Assert.False(await check.Set<UserProfile>().AnyAsync(p => p.UserId == me));
        await using var again = CreateContext();
        var retried = await Profiles(again).OnboardAsync(me, Onboarding());
        Assert.True(retried.Ok, retried.ErrorType);
        Assert.NotNull(await again.Users.Where(u => u.Id == me).Select(u => u.FriendRequestsHeldUntil).SingleAsync());
    }

    [IntegrationFact]
    public async Task A_rename_behind_a_held_account_row_answers_too_many_requests_and_does_not_use_the_name_change()
    {
        Guid me;
        string? before;
        await using (var seed = CreateContext())
        {
            me = (await BuddySeed.UsersAsync(seed, 1))[0];
            await SocialSeed.ProfileAsync(seed, me);
            before = await seed.Users.Where(u => u.Id == me).Select(u => u.Name).SingleAsync();
        }

        await using (var holder = CreateContext())
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            await HoldUserRowAsync(holder, me);
            await using var ctx = CreateContext();
            var watch = Stopwatch.StartNew();
            var result = await Profiles(ctx).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Name = "Brand New" });
            Assert.Equal(SocialErrorTypes.TooManyRequests, result.ErrorType);
            Assert.True(watch.Elapsed < MaxWait, $"waited {watch.Elapsed}");
        }

        await using (var check = CreateContext())
        {
            Assert.Equal(before, await check.Users.Where(u => u.Id == me).Select(u => u.Name).SingleAsync());
            Assert.Null(await check.Set<UserProfile>().Where(p => p.UserId == me).Select(p => p.NameChangedAt).SingleAsync());
        }
        await using var again = CreateContext();
        Assert.True((await Profiles(again).UpdateProfileAsync(me, new UpdateSocialProfileRequest { Name = "Brand New" })).Ok);
        Assert.Equal("Brand New", await again.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).SingleAsync());
    }

    [IntegrationFact]
    public async Task A_report_behind_an_uncommitted_report_of_the_same_outing_answers_too_many_requests_and_files_nothing()
    {
        Guid owner, viewer, trip;
        await using (var seed = CreateContext())
        {
            await ReportAccessTests.ReasonsAsync(seed);
            var u = await BuddySeed.UsersAsync(seed, 2);
            await SocialSeed.ProfileAsync(seed, u[0], SocialGenders.Female);
            await SocialSeed.ProfileAsync(seed, u[1]);
            (owner, viewer) = (u[0], u[1]);
            trip = await FeedKit.EventAsync(seed, owner, FeedKit.NewCity());
        }
        var request = new SocialReportRequest { Scope = SocialReportTypes.Plan, TripId = trip, ReasonId = ReportAccessTests.RudeReason, Note = "Asks for money" };

        await using (var holder = CreateContext())
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            holder.ListingReports.Add(new ListingReport
            {
                Id = Guid.NewGuid(), ListingId = trip, ListingType = SocialReportTypes.Event, ReporterUserId = viewer, ReportedUserId = owner,
                ReasonId = ReportAccessTests.RudeReason, Status = "Pending", CreatedAt = DateTime.UtcNow,
            });
            await holder.SaveChangesAsync();

            await using var ctx = CreateContext();
            var watch = Stopwatch.StartNew();
            var result = await AdminKit.Reports(ctx).ReportAsync(viewer, request);
            Assert.Equal(SocialErrorTypes.TooManyRequests, result.ErrorType);
            Assert.True(watch.Elapsed < MaxWait, $"waited {watch.Elapsed}");
        }

        await using var again = CreateContext();
        Assert.False(await again.ListingReports.AnyAsync(r => r.ListingId == trip && r.ReporterUserId == viewer));
        Assert.True((await AdminKit.Reports(again).ReportAsync(viewer, request)).Ok);
        Assert.Equal(1, await again.ListingReports.CountAsync(r => r.ListingId == trip && r.ReporterUserId == viewer));
    }

    // Always runs. Every transaction of the two services: method -> (lock timeout first, unit wrapped by LockTimeout.RunAsync).
    // The admin identity correction is not a user-facing write.
    [Theory]
    [InlineData("SocialProfileService.cs", "OnboardAsync,UpdateProfileAsync", "AdminSetIdentityAsync")]
    [InlineData("SocialReportService.cs", "ReportAsync", "")]
    public void The_user_facing_transactions_set_the_one_second_lock_timeout_through_the_one_helper(string file, string userFacing, string admin)
    {
        var lines = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Services", "Social", file))
            .ReplaceLineEndings("\n").Split('\n');
        var seen = new List<string>();
        var method = string.Empty;
        var unit = string.Empty;
        for (var i = 0; i < lines.Length; i++)
        {
            if (Regex.Match(lines[i], @"^    (?:public|private|internal)[^=;]*\s(\w+)\($") is { Success: true } multi) method = multi.Groups[1].Value;
            else if (Regex.Match(lines[i], @"^    (?:public|private|internal)[^=;]*\s(\w+)\(.*\)$") is { Success: true } single) method = single.Groups[1].Value;
            if (lines[i].Contains("PgRetry.OnceAsync", StringComparison.Ordinal)) unit = lines[i];
            if (!lines[i].Contains("BeginTransactionAsync(", StringComparison.Ordinal)) continue;
            seen.Add(method);
            if (admin.Split(',').Contains(method)) continue;
            Assert.True(lines[i + 1].Trim() == "await LockTimeout.SetAsync(db, c);", $"{file} {method}: {lines[i + 1].Trim()}");
            Assert.Matches(@"LockTimeout\.RunAsync\(\(\) => PgRetry\.OnceAsync", unit);
        }
        Assert.Equal(userFacing.Split(',').Concat(admin.Split(',', StringSplitOptions.RemoveEmptyEntries)), seen);
    }
}
