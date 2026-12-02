using Microsoft.Extensions.Caching.Memory;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Support.Buddy;
using RentNearBy.Tests.Support.Social;

namespace RentNearBy.Tests.Outings.Feed;

// The viewer's own district (owner decision 1): the stored, server-written district id of his last device point, {id, name}
// from one memoised lookup (a warm call runs no statement). A device point resolves inside a district, just outside its border
// (nearest active district within about 5 km) and to nothing outside every active district. A teleport city resolves through
// its catalog centre. No stored district, an inactive one and an unknown city are answers of their own and are not memoised.
// Each test draws its square district at a random point far from India. Needs RENTNEARBY_TEST_DB (PostGIS).
public class OwnDistrictResolverTests(TestDatabase db) : IntegrationTestBase(db)
{
    private async Task<Guid> SquareDistrictAsync(double lat, double lng, bool active = true)
    {
        await using var ctx = CreateContext();
        return await DistrictSquares.AddAsync(ctx, lat, lng, active);
    }

    private static OwnDistrictResolver Resolver(ApplicationDbContext ctx, ITripCityCatalog catalog, IMemoryCache memo)
        => new(catalog, new UnitOfWork(ctx), ctx, memo);

    [IntegrationFact]
    public async Task The_stored_own_district_answers_with_its_name_and_a_warm_call_runs_nothing()
    {
        var (lat, lng) = DistrictSquares.FarPoint();
        var district = await SquareDistrictAsync(lat, lng);
        using var memo = new MemoryCache(new MemoryCacheOptions());

        await using (var cold = Db.CreateCountingContext(out var coldCounter))
        {
            var answer = await Resolver(cold, new FeedKit.Catalog(), memo).OfViewerAsync(district);
            Assert.Equal(DistrictLookup.Found, answer.State);
            Assert.Equal(district, answer.District!.Id);
            Assert.StartsWith("Square ", answer.District.Name);
            Assert.Null(answer.CityKey);
            Assert.Equal(1, coldCounter.Count);
        }
        await using (var warm = Db.CreateCountingContext(out var warmCounter))
        {
            var again = await Resolver(warm, new FeedKit.Catalog(), memo).OfViewerAsync(district);
            Assert.Equal(district, again.District!.Id);
            Assert.Equal(0, warmCounter.Count);
        }
    }

    [IntegrationFact]
    public async Task The_own_district_never_reads_the_city_catalog()
    {
        var (lat, lng) = DistrictSquares.FarPoint();
        var district = await SquareDistrictAsync(lat, lng);
        using var memo = new MemoryCache(new MemoryCacheOptions());
        await using var ctx = CreateContext();
        var answer = await Resolver(ctx, new DownCatalog(), memo).OfViewerAsync(district);
        Assert.Equal(DistrictLookup.Found, answer.State);
        Assert.Equal(district, (await Resolver(ctx, new DownCatalog(), memo).OfPointAsync(lat, lng))!.Id);
    }

    [IntegrationFact]
    public async Task A_point_inside_a_district_resolves_to_it()
    {
        var (lat, lng) = DistrictSquares.FarPoint();
        var district = await SquareDistrictAsync(lat, lng);
        using var memo = new MemoryCache(new MemoryCacheOptions());
        await using var ctx = CreateContext();
        var resolver = Resolver(ctx, new FeedKit.Catalog(), memo);
        var centre = await resolver.OfPointAsync(lat, lng);
        Assert.Equal(district, centre!.Id);
        Assert.StartsWith("Square ", centre.Name);
        Assert.Equal(district, (await resolver.OfPointAsync(lat + 0.09, lng - 0.09))!.Id);
    }

    [IntegrationFact]
    public async Task A_point_just_outside_the_border_takes_the_nearest_active_district()
    {
        var (lat, lng) = DistrictSquares.FarPoint();
        var district = await SquareDistrictAsync(lat, lng);
        using var memo = new MemoryCache(new MemoryCacheOptions());
        await using var ctx = CreateContext();
        var border = await Resolver(ctx, new FeedKit.Catalog(), memo).OfPointAsync(lat + DistrictSquares.Half + 0.02, lng);
        Assert.Equal(district, border!.Id);
    }

    [IntegrationFact]
    public async Task A_point_outside_every_active_district_resolves_to_nothing()
    {
        var (lat, lng) = DistrictSquares.FarPoint();
        var active = await SquareDistrictAsync(lat, lng);
        await SquareDistrictAsync(lat + 1, lng, active: false);
        using var memo = new MemoryCache(new MemoryCacheOptions());
        await using var ctx = CreateContext();
        var resolver = Resolver(ctx, new FeedKit.Catalog(), memo);
        Assert.Null(await resolver.OfPointAsync(lat + 0.5, lng));
        Assert.Null(await resolver.OfPointAsync(lat + 1, lng));
        Assert.Equal(active, (await resolver.OfPointAsync(lat, lng))!.Id);
    }

    [IntegrationFact]
    public async Task No_stored_district_and_an_inactive_one_are_no_own_district()
    {
        var (lat, lng) = DistrictSquares.FarPoint();
        var inactive = await SquareDistrictAsync(lat, lng, active: false);
        using var memo = new MemoryCache(new MemoryCacheOptions());
        await using var ctx = Db.CreateCountingContext(out var counter);
        var resolver = Resolver(ctx, new FeedKit.Catalog(), memo);
        var none = await resolver.OfViewerAsync(null);
        Assert.Equal(DistrictLookup.NoOwnDistrict, none.State);
        Assert.Null(none.District);
        Assert.Equal(0, counter.Count);
        Assert.Equal(DistrictLookup.NoOwnDistrict, (await resolver.OfViewerAsync(inactive)).State);
        Assert.Equal(DistrictLookup.NoOwnDistrict, (await resolver.OfViewerAsync(Guid.NewGuid())).State);
    }

    [IntegrationFact]
    public async Task A_teleport_city_centre_gives_the_district_and_a_warm_call_runs_nothing()
    {
        var (lat, lng) = DistrictSquares.FarPoint();
        var district = await SquareDistrictAsync(lat, lng);
        var city = FeedKit.NewCity();
        var catalog = new FeedKit.Catalog(new TripCityInfo { CityKey = city, Name = "Centre", Latitude = lat, Longitude = lng });
        using var memo = new MemoryCache(new MemoryCacheOptions());

        await using (var cold = Db.CreateCountingContext(out var coldCounter))
        {
            var answer = await Resolver(cold, catalog, memo).OfCityAsync(city);
            Assert.Equal(DistrictLookup.Found, answer.State);
            Assert.Equal(district, answer.District!.Id);
            Assert.Equal(city, answer.CityKey);
            Assert.InRange(coldCounter.Count, 1, 2);
        }
        await using (var warm = Db.CreateCountingContext(out var warmCounter))
        {
            var resolver = Resolver(warm, catalog, memo);
            var again = await resolver.OfCityAsync(city);
            Assert.Equal(district, again.District!.Id);
            Assert.Equal(district, (await resolver.FindActiveAsync(district))!.Id);
            Assert.True(again.SameDistrictAs(await resolver.OfViewerAsync(district)));
            Assert.Equal(0, warmCounter.Count);
        }
    }

    [IntegrationFact]
    public async Task A_city_outside_every_active_district_has_no_district()
    {
        var (lat, lng) = DistrictSquares.FarPoint();
        await SquareDistrictAsync(lat, lng, active: false);
        var city = FeedKit.NewCity();
        var catalog = new FeedKit.Catalog(new TripCityInfo { CityKey = city, Name = "Nowhere", Latitude = lat, Longitude = lng });
        using var memo = new MemoryCache(new MemoryCacheOptions());
        await using var ctx = CreateContext();
        var answer = await Resolver(ctx, catalog, memo).OfCityAsync(city);
        Assert.Equal(DistrictLookup.NoDistrict, answer.State);
        Assert.Null(answer.District);
    }

    [IntegrationFact]
    public async Task An_unknown_city_is_its_own_answer_without_a_statement()
    {
        using var memo = new MemoryCache(new MemoryCacheOptions());
        await using var ctx = Db.CreateCountingContext(out var counter);
        var resolver = Resolver(ctx, new FeedKit.Catalog(), memo);
        Assert.Equal(DistrictLookup.UnknownCity, (await resolver.OfCityAsync(FeedKit.NewCity())).State);
        Assert.Equal(DistrictLookup.CatalogUnavailable, (await Resolver(ctx, new DownCatalog(), memo).OfCityAsync(FeedKit.NewCity())).State);
        Assert.Equal(0, counter.Count);
    }

    [IntegrationFact]
    public async Task An_inactive_or_unknown_district_id_is_null_and_never_memoised()
    {
        var (lat, lng) = DistrictSquares.FarPoint();
        var inactive = await SquareDistrictAsync(lat, lng, active: false);
        using var memo = new MemoryCache(new MemoryCacheOptions());
        await using var ctx = CreateContext();
        var resolver = Resolver(ctx, new FeedKit.Catalog(), memo);
        Assert.Null(await resolver.FindActiveAsync(inactive));
        var unknown = Guid.NewGuid();
        Assert.Null(await resolver.FindActiveAsync(unknown));
        Assert.False(memo.TryGetValue(OwnDistrictResolver.DistrictKey(unknown), out _));
        Assert.False(memo.TryGetValue(OwnDistrictResolver.DistrictKey(inactive), out _));
    }

    private sealed class DownCatalog : ITripCityCatalog
    {
        public Task<TripCityCatalogSnapshot?> GetAsync(CancellationToken ct = default) => Task.FromResult<TripCityCatalogSnapshot?>(null);

        public Task<(bool Available, TripCityInfo? City)> FindAsync(long cityKey, CancellationToken ct = default)
            => Task.FromResult<(bool, TripCityInfo?)>((false, null));

        public Task InvalidateAsync() => Task.CompletedTask;
    }
}
