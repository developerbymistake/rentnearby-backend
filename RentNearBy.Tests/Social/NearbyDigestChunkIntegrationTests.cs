using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

// Perf audit 2026-12-02 (FIX_PLAN F-03): the digest works in chunks of 200 outings, caps every outing at NearbyPerPostMax
// nearest-first, sends its pushes only after every chunk, and a failed chunk keeps the earlier ones and sends nothing.
// Needs RENTNEARBY_TEST_DB; skipped without it.
public class NearbyDigestChunkIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    }

    // Throws on the n-th chunk statement of one context (1-based); every other command passes.
    private sealed class FailingChunk(int failAt) : DbCommandInterceptor
    {
        public int Chunks;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FOR NO KEY UPDATE OF t SKIP LOCKED", StringComparison.Ordinal) && ++Chunks == failAt)
                throw new InvalidOperationException("chunk failed");
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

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

    private static NearbyDigestJob Digest(ApplicationDbContext ctx)
    {
        var catalog = new PlanCatalogSnapshot([SeekerPlan(SeekerPlanSeed.FreePlanId, true), SeekerPlan(SeekerPlanSeed.PlusPlanId, false)]);
        var inputs = new SeekerPlanInputs(new FixedPlanCatalog(catalog), new FixedPaymentFeature(PaymentFeatureStates.Off()));
        return new(ctx, new NoticeWriter(ctx), inputs, new FixedClock(DigestMorning), NullLogger<NearbyDigestJob>.Instance);
    }

    private ApplicationDbContext ContextWith(IInterceptor interceptor)
        => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(Db.ConnectionString!, o => o.UseNetTopologySuite())
            .AddInterceptors(interceptor)
            .Options);

    private async Task ResetDigestStateAsync()
    {
        await using var ctx = CreateContext();
        await ctx.Database.ExecuteSqlRawAsync("""UPDATE "UserProfiles" SET "LastDistrictId" = NULL WHERE "LastDistrictId" IS NOT NULL""");
        await ctx.Database.ExecuteSqlRawAsync(
            $"""UPDATE "Trips" SET "NearbyNotifiedAt" = now() WHERE "Visibility" = '{OutingVisibilities.Public}' AND "NearbyNotifiedAt" IS NULL""");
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
            Id = Guid.NewGuid(), Name = "Chunk " + Guid.NewGuid().ToString("N")[..8], StateName = "Test", IsActive = false,
            CreatedAt = DateTime.UtcNow, Boundary = new Polygon(ring) { SRID = 4326 },
        };
        ctx.Districts.Add(d);
        await ctx.SaveChangesAsync();
        return d.Id;
    }

    // Travellers with a profile whose last area is the district, synced just now.
    private async Task<List<Guid>> TravellersAsync(int n, Guid district)
    {
        await using var ctx = CreateContext();
        var ids = await BuddySeed.UsersAsync(ctx, n, "Near");
        foreach (var id in ids) await SocialSeed.ProfileAsync(ctx, id); // batch-loop
        await ctx.Set<UserProfile>().Where(p => ids.Contains(p.UserId)).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.LastDistrictId, district).SetProperty(p => p.LastDistrictAt, DateTime.UtcNow).SetProperty(p => p.NotifyNearbyTrips, true));
        return ids;
    }

    private async Task<Guid> PosterAsync()
    {
        await using var ctx = CreateContext();
        var id = (await BuddySeed.UsersAsync(ctx, 1, "Poster"))[0];
        await SocialSeed.ProfileAsync(ctx, id);
        return id;
    }

    // n public plans of one owner in one statement, created in a known order before today's cutoff.
    private async Task<List<Guid>> PlansAsync(Guid owner, int n)
    {
        await using var ctx = CreateContext();
        var now = DateTime.UtcNow;
        var trips = Enumerable.Range(0, n).Select(i => TripBuilder.Plan(owner, now).Visible(OutingVisibilities.Public).WithSeats(6)
            .CreatedAt(now.AddMinutes(-n + i)).Build()).ToList();
        ctx.Trips.AddRange(trips);
        await ctx.SaveChangesAsync();
        return trips.Select(t => t.Id).ToList();
    }

    private async Task<int> MarkedAsync(List<Guid> trips)
    {
        await using var ctx = CreateContext();
        return await ctx.Trips.CountAsync(t => trips.Contains(t.Id) && t.NearbyNotifiedAt != null);
    }

    private async Task<List<Guid>> NoticedAsync(Guid trip)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<UserNotice>().AsNoTracking().Where(n => n.Kind == NoticeKinds.NearbyPosted && n.TripId == trip)
            .Select(n => n.UserId).ToListAsync();
    }

    private async Task<int> BellsAsync(Guid user)
    {
        await using var ctx = CreateContext();
        return await ctx.Set<UserNotice>().CountAsync(n => n.Kind == NoticeKinds.NearbyPosted && n.UserId == user);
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

    private static string N(Guid id) => id.ToString("N");

    [IntegrationFact]
    public async Task Four_hundred_fifty_pending_plans_run_in_three_chunks_and_each_traveller_gets_one_push_with_the_full_count()
    {
        await ResetDigestStateAsync();
        var home = await DistrictAsync(29.38, 79.45);
        var readers = await TravellersAsync(2, home);
        var trips = await PlansAsync(await PosterAsync(), 450);

        var counter = new FailingChunk(failAt: int.MaxValue);
        await using (var ctx = ContextWith(counter))
            Assert.Equal(2, await Digest(ctx).RunAsync(default));

        Assert.Equal(3, counter.Chunks);
        Assert.Equal(450, await MarkedAsync(trips));
        foreach (var reader in readers) // batch-loop
        {
            Assert.Equal(450, await BellsAsync(reader));
            Assert.Equal(1, await OutboxAsync($"nearby:{N(reader)}:"));
            Assert.Equal("450 new plans near you", await BodyAsync($"nearby:{N(reader)}:{Day}"));
        }

        // A second full run the same day: nothing new to pick, the same key, no second push.
        await using (var ctx = CreateContext()) await Digest(ctx).RunAsync(default);
        foreach (var reader in readers) // batch-loop
        {
            Assert.Equal(450, await BellsAsync(reader));
            Assert.Equal(1, await OutboxAsync($"nearby:{N(reader)}:"));
        }
    }

    [IntegrationFact]
    public async Task A_failing_chunk_keeps_the_earlier_chunk_leaves_the_rest_pending_and_sends_no_push_until_the_retry()
    {
        await ResetDigestStateAsync();
        var home = await DistrictAsync(29.38, 79.45);
        var reader = (await TravellersAsync(1, home))[0];
        var trips = await PlansAsync(await PosterAsync(), 450);

        await using (var ctx = ContextWith(new FailingChunk(failAt: 2)))
            await Assert.ThrowsAsync<InvalidOperationException>(() => Digest(ctx).RunAsync(default));

        Assert.Equal(PostNotifyRules.NearbyPostsPerChunk, await MarkedAsync(trips));
        Assert.Equal(PostNotifyRules.NearbyPostsPerChunk, await MarkedAsync(trips.Take(PostNotifyRules.NearbyPostsPerChunk).ToList()));
        Assert.Equal(PostNotifyRules.NearbyPostsPerChunk, await BellsAsync(reader));
        Assert.Equal(0, await OutboxAsync($"nearby:{N(reader)}:"));

        // The retry of the job runner: the remaining chunks, then ONE push that counts every plan of the morning.
        await using (var ctx = CreateContext())
            Assert.Equal(1, await Digest(ctx).RunAsync(default));
        Assert.Equal(450, await MarkedAsync(trips));
        Assert.Equal(450, await BellsAsync(reader));
        Assert.Equal(1, await OutboxAsync($"nearby:{N(reader)}:"));
        Assert.Equal("450 new plans near you", await BodyAsync($"nearby:{N(reader)}:{Day}"));
    }

    [IntegrationFact]
    public async Task One_plan_reaches_at_most_the_cap_and_the_own_district_goes_before_a_district_100_km_away()
    {
        await ResetDigestStateAsync();
        var home = await DistrictAsync(29.38, 79.45);
        var away = await DistrictAsync(30.28, 79.45);   // about 100 km north, inside the 150 km reach
        var far = await DistrictAsync(19.07, 72.87);    // far beyond the reach
        var near = await TravellersAsync(30, home);
        var others = await TravellersAsync(40, away);
        var outside = await TravellersAsync(3, far);
        var trip = (await PlansAsync(await PosterAsync(), 1))[0];

        await using (var ctx = CreateContext()) await Digest(ctx).RunAsync(default);

        var noticed = await NoticedAsync(trip);
        Assert.Equal(PostNotifyRules.NearbyPerPostMax, noticed.Count);
        Assert.Equal(noticed.Count, noticed.Distinct().Count());
        Assert.All(near, u => Assert.Contains(u, noticed));
        Assert.Equal(PostNotifyRules.NearbyPerPostMax - near.Count, noticed.Count(u => others.Contains(u)));
        Assert.DoesNotContain(noticed, u => outside.Contains(u));
    }

    [IntegrationFact]
    public async Task A_traveller_who_is_a_member_a_requester_blocked_or_switched_off_never_takes_a_place_of_the_cap()
    {
        await ResetDigestStateAsync();
        var home = await DistrictAsync(29.38, 79.45);
        var good = await TravellersAsync(4, home);
        var skipped = await TravellersAsync(4, home);
        var poster = await PosterAsync();
        var trip = (await PlansAsync(poster, 1))[0];
        await using (var ctx = CreateContext())
        {
            await BuddySeed.MembersAsync(ctx, trip, poster, [skipped[0]]);
            ctx.Add(OutingRows.JoinRequest(trip, poster, skipped[1], JoinRequestStatuses.Declined));
            ctx.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = poster, BlockedId = skipped[2], CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
            await ctx.Set<UserProfile>().Where(p => p.UserId == skipped[3]).ExecuteUpdateAsync(s => s.SetProperty(p => p.NotifyNearbyTrips, false));
            // The seeded member took a seat: the plan must still have a free one to be sent.
            await ctx.Trips.Where(t => t.Id == trip).ExecuteUpdateAsync(s => s.SetProperty(t => t.MemberCount, (short)1));
        }

        await using (var ctx = CreateContext()) await Digest(ctx).RunAsync(default);

        Assert.Equal(good.Order(), (await NoticedAsync(trip)).Order());
    }
}
