using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Owner.Be2;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Outings;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Social;

// The 07:00 IST nearby digest (NearbyDigestJob) end to end on PostGIS, over outings seeded with OutingSeed: one bell row and one
// push per eligible traveller, never twice, only live public outings of a public owner, the gender, block, area and switch rules.
// Rewrite of the digest cases of the pruned PostNotifyIntegrationTests. Needs RENTNEARBY_TEST_DB; skipped without it.
public class NearbyDigestIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    }

    // Tomorrow 08:00 IST: every outing seeded in the test is before that day's 07:00 IST cutoff.
    private static DateTime DigestMorning => IstTime.AtUtc(IstTime.TodayIst(DateTime.UtcNow).AddDays(1), 8);

    private static string Day => IstTime.TodayIst(DigestMorning).ToString("yyyyMMdd");

    private static CatalogPlan SeekerPlan(Guid id, bool isDefault)
    {
        Func<string, int> value = isDefault ? SeekerPlanKeys.FreeDefault : SeekerPlanKeys.PlusDefault;
        var features = SeekerPlanKeys.All.ToDictionary(k => k, value);
        return new CatalogPlan(id, PlanFeatures.Seeker, isDefault ? SeekerPlanSeed.FreeCode : SeekerPlanSeed.PlusCode,
            isDefault ? "Free" : SeekerPlanSeed.PlusName, null, isDefault, true, 0, isDefault ? 0 : 1, features, PlanFeatureValues.From(features),
            Array.Empty<CatalogPrice>(), isDefault ? null : SeekerPlanSeed.PlayProductId);
    }

    // Payment off: the near-me switch is the highest value over the enabled Seeker plans, so every traveller qualifies.
    private static NearbyDigestJob Digest(ApplicationDbContext ctx, DateTime utc)
    {
        var catalog = new PlanCatalogSnapshot([SeekerPlan(SeekerPlanSeed.FreePlanId, true), SeekerPlan(SeekerPlanSeed.PlusPlanId, false)]);
        var inputs = new SeekerPlanInputs(new FixedPlanCatalog(catalog), new FixedPaymentFeature(PaymentFeatureStates.Off()));
        return new(ctx, new NoticeWriter(ctx), inputs, new FixedClock(utc), NullLogger<NearbyDigestJob>.Instance);
    }

    private static SocialProfileService Profiles(ApplicationDbContext ctx) => new RentNearBy.Tests.Friends.ProfileKit(ctx).Service;

    private async Task<Guid> PersonAsync(string gender = SocialGenders.Male, bool isPrivate = false)
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1))[0];
        await SocialSeed.ProfileAsync(ctx, id, gender, isPrivate: isPrivate);
        return id;
    }

    private async Task<Guid> DistrictAsync(double lat, double lng)
    {
        await using var ctx = CreateContext();
        var ring = new LinearRing(
        [
            new Coordinate(lng - 0.2, lat - 0.2), new Coordinate(lng + 0.2, lat - 0.2), new Coordinate(lng + 0.2, lat + 0.2),
            new Coordinate(lng - 0.2, lat + 0.2), new Coordinate(lng - 0.2, lat - 0.2),
        ]);
        var d = new District
        {
            Id = Guid.NewGuid(), Name = "Digest " + Guid.NewGuid().ToString("N")[..8], StateName = "Test", IsActive = false,
            CreatedAt = DateTime.UtcNow, Boundary = new Polygon(ring) { SRID = 4326 },
        };
        ctx.Districts.Add(d);
        await ctx.SaveChangesAsync();
        return d.Id;
    }

    // The digest reads every area and every pending public outing of the shared test database: start from a clean state.
    private async Task ResetDigestStateAsync()
    {
        await using var ctx = CreateContext();
        await ctx.Database.ExecuteSqlRawAsync("""UPDATE "UserProfiles" SET "LastDistrictId" = NULL WHERE "LastDistrictId" IS NOT NULL""");
        await ctx.Database.ExecuteSqlRawAsync(
            $"""UPDATE "Trips" SET "NearbyNotifiedAt" = now() WHERE "Visibility" = '{OutingVisibilities.Public}' AND "NearbyNotifiedAt" IS NULL""");
    }

    private async Task AreaAsync(Guid me, Guid district, TimeSpan? age = null)
    {
        await using var ctx = CreateContext();
        Assert.True((await Profiles(ctx).SetAreaAsync(me, district)).Ok);
        if (age is { } a)
            await ctx.Set<UserProfile>().Where(p => p.UserId == me).ExecuteUpdateAsync(s => s.SetProperty(p => p.LastDistrictAt, DateTime.UtcNow - a));
    }

    private async Task<Guid> PlanAsync(Guid owner, string visibility = OutingVisibilities.Public, string joinGender = JoinGenders.Anyone)
    {
        await using var ctx = CreateContext();
        return await OutingSeed.PlanAsync(ctx, owner, visibility, joinGender);
    }

    private async Task<int> OutboxAsync(string prefix)
    {
        await using var ctx = CreateContext();
        return await ctx.OutboxMessages.CountAsync(o => o.Key.StartsWith(prefix));
    }

    private async Task<string> BodyAsync(string key)
    {
        await using var ctx = CreateContext();
        var payload = await ctx.OutboxMessages.Where(o => o.Key == key).Select(o => o.Payload).SingleAsync();
        return System.Text.Json.JsonSerializer.Deserialize<OutboxPushPayload>(payload,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!.Body;
    }

    private async Task<List<Guid>> NoticedAsync(Guid trip)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<UserNotice>().AsNoTracking().Where(n => n.Kind == NoticeKinds.NearbyPosted && n.TripId == trip)
            .Select(n => n.UserId).ToListAsync();
    }

    private static string N(Guid id) => id.ToString("N");

    [IntegrationFact]
    public async Task Morning_digest_tells_each_eligible_traveller_once_and_a_second_run_sends_nothing()
    {
        await ResetDigestStateAsync();
        var home = await DistrictAsync(29.38, 79.45);   // Nainital
        var far = await DistrictAsync(19.07, 72.87);    // Mumbai, far beyond 150 km
        var poster = await PersonAsync();
        var near = await PersonAsync();
        var woman = await PersonAsync(SocialGenders.Female);
        var off = await PersonAsync();
        var stale = await PersonAsync();
        var away = await PersonAsync();
        var blocked = await PersonAsync();
        foreach (var u in new[] { near, woman, off, blocked }) await AreaAsync(u, home); // batch-loop
        await AreaAsync(stale, home, TimeSpan.FromDays(31));
        await AreaAsync(away, far);
        await using (var ctx = CreateContext())
        {
            Assert.True((await Profiles(ctx).UpdatePrivacyAsync(off, new UpdatePrivacyRequest { NotifyNearbyTrips = false })).Ok);
            ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = blocked, BlockedId = poster, CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }
        var trip = await PlanAsync(poster, joinGender: JoinGenders.Men);

        await using (var ctx = CreateContext()) Assert.True(await Digest(ctx, DigestMorning).RunAsync(default) >= 1);
        Assert.Equal([near], await NoticedAsync(trip));
        Assert.Equal(1, await OutboxAsync($"nearby:{N(near)}:{Day}"));
        Assert.EndsWith("made a plan near you", await BodyAsync($"nearby:{N(near)}:{Day}"));
        foreach (var u in new[] { woman, off, stale, away, blocked, poster })
            Assert.Equal(0, await OutboxAsync($"nearby:{N(u)}:")); // batch-loop

        await using (var ctx = CreateContext()) await Digest(ctx, DigestMorning).RunAsync(default);
        Assert.Equal([near], await NoticedAsync(trip));
        Assert.Equal(1, await OutboxAsync($"nearby:{N(near)}:"));
        await using var check = CreateContext();
        Assert.NotNull((await check.Trips.AsNoTracking().SingleAsync(t => t.Id == trip)).NearbyNotifiedAt);
    }

    [IntegrationFact]
    public async Task Several_new_plans_merge_into_one_counted_push()
    {
        await ResetDigestStateAsync();
        var home = await DistrictAsync(29.38, 79.45);
        var reader = await PersonAsync();
        await AreaAsync(reader, home);
        var a = await PlanAsync(await PersonAsync());
        var b = await PlanAsync(await PersonAsync());

        await using (var ctx = CreateContext()) await Digest(ctx, DigestMorning).RunAsync(default);
        Assert.Contains(reader, await NoticedAsync(a));
        Assert.Contains(reader, await NoticedAsync(b));
        Assert.Equal(1, await OutboxAsync($"nearby:{N(reader)}:"));
        Assert.Equal("2 new plans near you", await BodyAsync($"nearby:{N(reader)}:{Day}"));
    }

    [IntegrationFact]
    public async Task Only_live_public_plans_of_a_public_owner_reach_a_stranger_and_a_late_run_waits_for_the_morning()
    {
        await ResetDigestStateAsync();
        var home = await DistrictAsync(29.38, 79.45);
        var reader = await PersonAsync();
        await AreaAsync(reader, home);
        var friendsOnly = await PlanAsync(await PersonAsync(), OutingVisibilities.Friends);
        var inviteOnly = await PlanAsync(await PersonAsync(), OutingVisibilities.InviteOnly);
        var privateOwner = await PlanAsync(await PersonAsync(isPrivate: true));
        var hidden = await PlanAsync(await PersonAsync());
        var full = await PlanAsync(await PersonAsync());
        await using (var ctx = CreateContext())
        {
            await ctx.Trips.Where(t => t.Id == hidden).ExecuteUpdateAsync(s => s.SetProperty(t => t.HiddenByAdminAt, DateTime.UtcNow));
            await ctx.Trips.Where(t => t.Id == full).ExecuteUpdateAsync(s => s.SetProperty(t => t.MemberCount, t => t.Seats));
        }
        var open = await PlanAsync(await PersonAsync());

        // 22:00 IST: past the catch-up window, nothing is sent and the plan waits for the next morning.
        await using (var ctx = CreateContext())
            Assert.Equal(0, await Digest(ctx, IstTime.AtUtc(IstTime.TodayIst(DigestMorning), 22)).RunAsync(default));
        await using (var ctx = CreateContext())
            Assert.Null((await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == open)).NearbyNotifiedAt);

        await using (var ctx = CreateContext()) await Digest(ctx, DigestMorning).RunAsync(default);
        foreach (var t in new[] { friendsOnly, inviteOnly, privateOwner, hidden, full })
            Assert.Empty(await NoticedAsync(t)); // batch-loop
        Assert.Contains(reader, await NoticedAsync(open));
    }
}
