using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Extensions;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.People;
using RentNearBy.Tests.Outings.Feed;
using RentNearBy.Tests.Owner.Be2;
using RentNearBy.Tests.Support;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Explore;

// EXPLORE_ARCH 11 against Postgres, with the REAL services of the composition (resolved from AddApplicationServices, so the
// readers of XB-FEED and XB-PPL are the ones that ship): /trips/explore warm 4 / cold <= 8, /trips/destinations warm 1 /
// cold 2, /trips/happening switch on warm 3 / cold 5, switch off warm 2 / cold 4, whatever the number of cards. Process
// memos (payment config, plan catalog, the 1 hour district memo) are primed first; the district memo miss is pinned apart.
// Needs RENTNEARBY_TEST_DB.
public class ExploreStatementCountTests(TestDatabase db) : IntegrationTestBase(db)
{
    private sealed class Rig : IAsyncDisposable
    {
        public QueryCounter Counter { get; } = new();
        public WebApplication App { get; }

        public Rig(string connectionString, TripCityInfo city, bool? paymentOn = null, params TripCityInfo[] more)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DATABASE_URL"] = connectionString,
                ["Jwt:Key"] = "unit-test-signing-key-unit-test-signing-key",
            });
            builder.Services.AddApplicationServices(builder.Configuration);
            var options = QueryCounterExtensions.CountingOptions(connectionString, Counter);
            builder.Services.AddScoped(_ => new ApplicationDbContext(options));
            builder.Services.AddSingleton<IFeedPageStore>(new FeedCacheTests.MemoryStore());
            builder.Services.AddSingleton<ITripCityCatalog>(new FeedKit.Catalog([city, .. more]));
            if (paymentOn is { } on)
            {
                // Payment on + no plan = Free (People Near You and Travel mode off); payment off = every switch on.
                builder.Services.AddSingleton<IPlanCatalogCache>(new FixedPlanCatalog(new PlanCatalogSnapshot([SeekerPlan(false), SeekerPlan(true)])));
                builder.Services.AddSingleton<IPaymentFeatureReader>(new FixedPaymentFeature(on ? PaymentFeatureStates.On() : PaymentFeatureStates.Off()));
            }
            App = builder.Build();
        }

        public async Task<int> CountAsync(Func<ExploreReader, Task> run, Func<IServiceProvider, Task>? prime = null)
        {
            await using var scope = App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IPaymentFeatureReader>().GetAsync();
            await scope.ServiceProvider.GetRequiredService<IPlanCatalogCache>().GetAsync();
            if (prime is not null) await prime(scope.ServiceProvider);
            Counter.Reset();
            await run(scope.ServiceProvider.GetRequiredService<ExploreReader>());
            return Counter.Count;
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private async Task<(Guid Viewer, long City)> SeedAsync(int plans)
    {
        var city = FeedKit.NewCity();
        await using var seed = CreateContext();
        var ids = await BuddySeed.UsersAsync(seed, 2);
        await SocialSeed.ProfileAsync(seed, ids[0]);
        await SocialSeed.ProfileAsync(seed, ids[1]);
        var members = await BuddySeed.UsersAsync(seed, 2);
        for (var i = 0; i < plans; i++)
        {
            var trip = await FeedKit.PlanAsync(seed, ids[1], city);
            if (i % 3 == 0) await BuddySeed.MembersAsync(seed, trip, ids[1], members);
        }
        return (ids[0], city);
    }

    private static TripCityInfo CityInfo(long key) => new() { CityKey = key, Name = "City " + key, StateName = "Uttarakhand", Latitude = 29.38, Longitude = 79.45 };

    private static TripCityInfo CityAt(long key, double lat, double lng) => new() { CityKey = key, Name = "City " + key, StateName = "Test", Latitude = lat, Longitude = lng };

    private static CatalogPlan SeekerPlan(bool plus)
    {
        var features = SeekerPlanKeys.All.ToDictionary(k => k, k => plus ? SeekerPlanKeys.PlusDefault(k) : SeekerPlanKeys.FreeDefault(k));
        return new CatalogPlan(plus ? SeekerPlanSeed.PlusPlanId : SeekerPlanSeed.FreePlanId, PlanFeatures.Seeker,
            plus ? SeekerPlanSeed.PlusCode : SeekerPlanSeed.FreeCode, plus ? SeekerPlanSeed.PlusName : "Free", null, !plus, true, 0, plus ? 1 : 0,
            features, PlanFeatureValues.From(features), [], plus ? SeekerPlanSeed.PlayProductId : null);
    }

    // One square district at a far point with its catalog city, events and fresh people in it.
    private sealed record Area(Guid District, TripCityInfo City);

    private async Task<Area> AreaAsync(int events, int people)
    {
        var (lat, lng) = DistrictSquares.FarPoint();
        var city = CityAt(FeedKit.NewCity(), lat, lng);
        await using var seed = CreateContext();
        var district = await DistrictSquares.AddAsync(seed, lat, lng);
        var owner = (await BuddySeed.UsersAsync(seed, 1))[0];
        await SocialSeed.ProfileAsync(seed, owner);
        for (var i = 0; i < events; i++)
            await FeedKit.EventAsync(seed, owner, city.CityKey, t => { t.DistrictId = district; t.CityLatitude = lat; t.CityLongitude = lng; });
        await PeopleKit.PeopleAsync(seed, people, PeopleKit.InDistrict(district));
        return new Area(district, city);
    }

    private async Task<Guid> ViewerAsync(Guid ownDistrict)
    {
        await using var seed = CreateContext();
        return await PeopleKit.PersonAsync(seed, profile: p => { p.OwnDistrictId = ownDistrict; p.OwnDistrictSetAt = DateTime.UtcNow.AddDays(-1); });
    }

    // The 1 hour process memo of OwnDistrictResolver ({id, name} per district id and per city key), like the payment memo.
    private static Func<IServiceProvider, Task> DistrictMemo(Guid own, long? teleport = null) => async sp =>
    {
        var districts = sp.GetRequiredService<IOwnDistrict>();
        await districts.FindActiveAsync(own);
        if (teleport is { } city) await districts.OfCityAsync(city);
    };

    private static async Task<HappeningDto> OkAsync(ExploreReader r, Guid viewer, long? city)
    {
        var outcome = await r.HappeningAsync(viewer, city);
        Assert.True(outcome.Ok, outcome.ErrorType);
        return outcome.Value!;
    }

    [IntegrationTheory]
    [InlineData(2)]
    [InlineData(12)]
    public async Task Explore_is_four_statements_warm_and_at_most_eight_cold(int plans)
    {
        var (viewer, city) = await SeedAsync(plans);
        await using var rig = new Rig(Db.ConnectionString!, CityInfo(city));

        var cold = await rig.CountAsync(r => r.HomeAsync(viewer));
        Assert.True(cold <= 8, $"cold explore ran {cold} statements: {string.Join(" | ", rig.Counter.Commands)}");
        var warm = await rig.CountAsync(r => r.HomeAsync(viewer));
        Assert.True(warm <= 4, $"warm explore ran {warm} statements: {string.Join(" | ", rig.Counter.Commands)}");
    }

    [IntegrationTheory]
    [InlineData(2)]
    [InlineData(12)]
    public async Task Destinations_are_one_statement_warm_and_at_most_two_cold(int plans)
    {
        var (viewer, city) = await SeedAsync(plans);
        await using var rig = new Rig(Db.ConnectionString!, CityInfo(city));

        var cold = await rig.CountAsync(r => r.DestinationsAsync(viewer, 30));
        Assert.True(cold <= 2, $"cold destinations ran {cold} statements: {string.Join(" | ", rig.Counter.Commands)}");
        var warm = await rig.CountAsync(r => r.DestinationsAsync(viewer, 30));
        Assert.True(warm <= 1, $"warm destinations ran {warm} statements: {string.Join(" | ", rig.Counter.Commands)}");
    }

    [IntegrationTheory]
    [InlineData(2, 2)]
    [InlineData(12, 11)]
    public async Task Happening_own_district_switch_on_is_three_statements_warm_and_five_cold(int events, int people)
    {
        var area = await AreaAsync(events, people);
        var viewer = await ViewerAsync(area.District);
        await using var rig = new Rig(Db.ConnectionString!, area.City, paymentOn: false);

        HappeningDto? shown = null;
        var cold = await rig.CountAsync(async r => shown = await OkAsync(r, viewer, null), DistrictMemo(area.District));
        Assert.True(cold <= 5, $"cold happening ran {cold} statements: {string.Join(" | ", rig.Counter.Commands)}");
        Assert.True(shown!.Own);
        Assert.Equal(NearPeopleStates.Open, shown.People.State);
        Assert.NotEmpty(shown.People.Items);
        Assert.NotEmpty(shown.Events.Items);
        var warm = await rig.CountAsync(r => OkAsync(r, viewer, null));
        Assert.True(warm <= 3, $"warm happening ran {warm} statements: {string.Join(" | ", rig.Counter.Commands)}");
    }

    [IntegrationTheory]
    [InlineData(2, 2)]
    [InlineData(12, 11)]
    public async Task Happening_own_district_switch_off_is_two_statements_warm_and_four_cold(int events, int people)
    {
        var area = await AreaAsync(events, people);
        var viewer = await ViewerAsync(area.District);
        await using var rig = new Rig(Db.ConnectionString!, area.City, paymentOn: true);

        HappeningDto? shown = null;
        var cold = await rig.CountAsync(async r => shown = await OkAsync(r, viewer, null), DistrictMemo(area.District));
        Assert.True(cold <= 4, $"cold happening ran {cold} statements: {string.Join(" | ", rig.Counter.Commands)}");
        Assert.Equal(NearPeopleStates.Locked, shown!.People.State);
        Assert.Empty(shown.People.Items);
        Assert.Equal(Math.Min(people, OutingLimits.PeopleNearLockedMax), shown.People.LockedCount);
        var warm = await rig.CountAsync(r => OkAsync(r, viewer, null));
        Assert.True(warm <= 2, $"warm happening ran {warm} statements: {string.Join(" | ", rig.Counter.Commands)}");
    }

    [IntegrationTheory]
    [InlineData(2, 2)]
    [InlineData(12, 11)]
    public async Task Happening_teleport_is_three_statements_warm_and_five_cold(int events, int people)
    {
        var home = await AreaAsync(0, 0);
        var away = await AreaAsync(events, people);
        var viewer = await ViewerAsync(home.District);
        await using var rig = new Rig(Db.ConnectionString!, home.City, paymentOn: false, away.City);

        HappeningDto? shown = null;
        var cold = await rig.CountAsync(async r => shown = await OkAsync(r, viewer, away.City.CityKey), DistrictMemo(home.District, away.City.CityKey));
        Assert.True(cold <= 5, $"cold teleport ran {cold} statements: {string.Join(" | ", rig.Counter.Commands)}");
        Assert.False(shown!.Own);
        Assert.Equal(away.District, shown.District!.Id);
        Assert.NotEmpty(shown.People.Items);
        Assert.NotEmpty(shown.Events.Items);
        var warm = await rig.CountAsync(r => OkAsync(r, viewer, away.City.CityKey));
        Assert.True(warm <= 3, $"warm teleport ran {warm} statements: {string.Join(" | ", rig.Counter.Commands)}");
    }

    [IntegrationFact]
    public async Task Happening_teleport_refused_without_travel_mode_reads_only_the_head()
    {
        var home = await AreaAsync(0, 0);
        var away = await AreaAsync(2, 2);
        var viewer = await ViewerAsync(home.District);
        await using var rig = new Rig(Db.ConnectionString!, home.City, paymentOn: true, away.City);

        var refused = await rig.CountAsync(async r =>
            Assert.Equal(SocialErrorTypes.PlusRequired, (await r.HappeningAsync(viewer, away.City.CityKey)).ErrorType),
            DistrictMemo(home.District, away.City.CityKey));
        Assert.True(refused <= 1, $"refused teleport ran {refused} statements: {string.Join(" | ", rig.Counter.Commands)}");
    }

    // A district memo miss (first request for that district in the process inside the hour): own +1 (the {id, name} read),
    // teleport +2 (the point-in-district read and the {id, name} read); the own district is never read on a teleport.
    [IntegrationFact]
    public async Task Happening_district_memo_miss_adds_one_statement_own_and_two_on_a_teleport()
    {
        var home = await AreaAsync(2, 2);
        var away = await AreaAsync(2, 2);
        var viewer = await ViewerAsync(home.District);

        await using (var own = new Rig(Db.ConnectionString!, home.City, paymentOn: false))
        {
            var cold = await own.CountAsync(r => OkAsync(r, viewer, null));
            Assert.True(cold <= 6, $"memo-cold own happening ran {cold} statements: {string.Join(" | ", own.Counter.Commands)}");
        }

        await using var teleport = new Rig(Db.ConnectionString!, home.City, paymentOn: false, away.City);
        var coldTeleport = await teleport.CountAsync(r => OkAsync(r, viewer, away.City.CityKey));
        Assert.True(coldTeleport <= 7, $"memo-cold teleport ran {coldTeleport} statements: {string.Join(" | ", teleport.Counter.Commands)}");
    }
}
