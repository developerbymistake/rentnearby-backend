using System.Reflection;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Regression;

// 04 row 57: on a fresh database every paid plan has exactly ONE price (1 month, cycle-1m), the Seeker plans carry exactly
// the Seeker keys with Free 4 / 2 and Plus 10 / 6, and nothing is seeded with a trial. Prices unchanged: Stay 500, Taxi 300,
// Seeker 200. Seeds inside a transaction that is rolled back. Needs RENTNEARBY_TEST_DB (PostGIS); WRITTEN, NOT RUN.
public class OneMonthSeedGuardTests(TestDatabase db) : IntegrationTestBase(db)
{
    [IntegrationFact]
    public async Task Fresh_catalog_has_one_monthly_price_per_paid_plan()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = CreateContext();
        await using var tx = await ctx.Database.BeginTransactionAsync(ct);
        if (!await ctx.Plans.AnyAsync(p => p.FeatureKey != PlanFeatures.Seeker, ct))
        {
            var seed = typeof(DataSeeder).GetMethod("SeedPlansAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
            await (Task)seed.Invoke(null, [ctx])!;
        }
        await DataSeeder.SeedSeekerPlansAsync(ctx);

        var plans = await ctx.Plans.AsNoTracking().Include(p => p.Prices).Include(p => p.Features).ToListAsync(ct);
        foreach (var feature in PlanFeatures.Purchasable)
        {
            var free = Assert.Single(plans, p => p.FeatureKey == feature && p.IsDefault);
            Assert.Empty(free.Prices);
            var paid = Assert.Single(plans, p => p.FeatureKey == feature && !p.IsDefault);
            var price = Assert.Single(paid.Prices);
            Assert.Equal((short)1, price.CycleMonths);
            Assert.Equal("cycle-1m", price.PlayBasePlanId);
            Assert.True(price.IsEnabled);
            Assert.Null(price.PlayTrialOfferId);
            Assert.Equal(feature switch { ListingKinds.Stay => 500, ListingKinds.Taxi => 300, _ => 200 }, price.PriceInr);
            Assert.Equal(0, paid.TrialDays);
            Assert.NotNull(paid.PlayProductId);
        }

        var seekerFree = plans.Single(p => p.Id == SeekerPlanSeed.FreePlanId);
        var seekerPlus = plans.Single(p => p.Id == SeekerPlanSeed.PlusPlanId);
        Assert.Equal(SeekerPlanKeys.All.OrderBy(k => k), seekerFree.Features.Select(f => f.Key).OrderBy(k => k));
        Assert.Equal(SeekerPlanKeys.All.OrderBy(k => k), seekerPlus.Features.Select(f => f.Key).OrderBy(k => k));
        static int Of(Plan plan, string key) => plan.Features.Single(f => f.Key == key).Value;
        Assert.Equal((4, 10), (Of(seekerFree, SeekerPlanKeys.Plans), Of(seekerPlus, SeekerPlanKeys.Plans)));
        Assert.Equal((2, 6), (Of(seekerFree, SeekerPlanKeys.Events), Of(seekerPlus, SeekerPlanKeys.Events)));
        Assert.Equal((0, 1), (Of(seekerFree, SeekerPlanKeys.GenderOnlyTrips), Of(seekerPlus, SeekerPlanKeys.GenderOnlyTrips)));
        Assert.Equal(SeekerPlanSeed.Price1mId, seekerPlus.Prices.Single().Id);
        Assert.DoesNotContain(plans.SelectMany(p => p.Features), f => SeekerPlanKeys.Removed.Contains(f.Key));

        await tx.RollbackAsync(ct);
    }

    [Fact]
    public void Seeder_source_names_one_cycle_only()
    {
        var seeder = OutingModel.Sources("RentNearBy.Infrastructure", "Data").Single(f => f.Path.EndsWith("DataSeeder.cs", StringComparison.Ordinal)).Text;
        Assert.DoesNotMatch(@"CycleMonths\s*=\s*(3|12)\b", seeder);
        Assert.DoesNotMatch(@"cycle-(3|12)m", seeder);
        Assert.DoesNotMatch(@"TrialDays\s*=\s*[1-9]", seeder);
        Assert.Contains("PlayBasePlanId = \"cycle-1m\"", seeder);
    }
}
