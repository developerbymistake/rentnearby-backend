using NetTopologySuite.Geometries;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;

namespace RentNearBy.Tests.Explore;

// Z24: an event's DistrictId comes from its venue point, the city centre is the fallback and the only point of a plan;
// a venue edit re-resolves it (EditSql), a plan edit never touches it.
public class EventDistrictTests
{
    private const double CityLat = 29.38, CityLng = 79.45;
    private const double VenueLat = 29.60, VenueLng = 79.80;
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    private static Func<double, double, Task<Guid?>> Map(List<(double, double)> asked) => (lat, lng) =>
    {
        asked.Add((lat, lng));
        Guid? found = (lat, lng) switch
        {
            (CityLat, CityLng) => A,
            (VenueLat, VenueLng) => B,
            _ => null,
        };
        return Task.FromResult(found);
    };

    [Fact]
    public async Task An_event_with_its_venue_in_district_b_and_the_city_centre_in_a_lands_in_b()
    {
        var asked = new List<(double, double)>();
        var d = await OutingService.ResolveDistrictAsync(Map(asked), OutingKinds.Event, VenueLat, VenueLng, CityLat, CityLng);
        Assert.Equal(B, d);
        Assert.Equal([(VenueLat, VenueLng)], asked);
    }

    [Fact]
    public async Task A_plan_keeps_the_city_centre_even_with_a_place_point()
    {
        var asked = new List<(double, double)>();
        var d = await OutingService.ResolveDistrictAsync(Map(asked), OutingKinds.Plan, VenueLat, VenueLng, CityLat, CityLng);
        Assert.Equal(A, d);
        Assert.Equal([(CityLat, CityLng)], asked);
    }

    [Fact]
    public async Task An_event_without_a_venue_point_uses_the_city_centre()
    {
        var asked = new List<(double, double)>();
        Assert.Equal(A, await OutingService.ResolveDistrictAsync(Map(asked), OutingKinds.Event, null, null, CityLat, CityLng));
        Assert.Equal([(CityLat, CityLng)], asked);
    }

    [Fact]
    public async Task A_venue_in_no_active_district_falls_back_to_the_city_centre()
    {
        var asked = new List<(double, double)>();
        Assert.Equal(A, await OutingService.ResolveDistrictAsync(Map(asked), OutingKinds.Event, 10, 10, CityLat, CityLng));
        Assert.Equal([(10d, 10d), (CityLat, CityLng)], asked);
    }

    [Fact]
    public async Task Neither_point_in_a_district_is_null()
        => Assert.Null(await OutingService.ResolveDistrictAsync(Map([]), OutingKinds.Event, 10, 10, 11, 11));

    private static string ServiceSource()
        => File.ReadAllText(Path.Combine(ExploreRouteTests.Root(), "RentNearBy.Infrastructure", "Services", "Outings", "OutingService.cs"));

    [Fact]
    public void Create_resolves_through_the_venue_rule_and_never_from_the_city_centre_alone()
    {
        var src = ServiceSource();
        Assert.Contains("trip.DistrictId = await DistrictOfAsync(trip.Kind, trip.PlaceLatitude, trip.PlaceLongitude, trip.CityLatitude, trip.CityLongitude);", src);
        Assert.DoesNotContain("FindActiveContainingAsync(trip.CityLatitude, trip.CityLongitude)", src);
    }

    [Fact]
    public void A_venue_edit_rewrites_the_district_and_any_other_edit_keeps_it()
    {
        var src = ServiceSource();
        Assert.Contains("\"DistrictId\" = CASE WHEN @venueChanged THEN @district ELSE t.\"DistrictId\" END", src);
        Assert.Contains("new NpgsqlParameter(\"venueChanged\", NpgsqlDbType.Boolean) { Value = place is not null }", src);
        Assert.Contains("await DistrictOfAsync(own.Kind, place.Latitude, place.Longitude, own.CityLatitude, own.CityLongitude)", src);
    }
}

// The same rule against PostGIS: two adjacent active districts, the venue in B and the city centre in A.
public class EventDistrictIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static Polygon Square(double minLng, double minLat, double maxLng, double maxLat)
        => new(new LinearRing([
            new Coordinate(minLng, minLat), new Coordinate(maxLng, minLat), new Coordinate(maxLng, maxLat),
            new Coordinate(minLng, maxLat), new Coordinate(minLng, minLat),
        ])) { SRID = 4326 };

    [IntegrationFact]
    public async Task Venue_in_b_lands_in_b_a_plan_and_a_venue_less_event_land_in_a()
    {
        var a = new District { Id = Guid.NewGuid(), Name = "ZA " + Guid.NewGuid().ToString("N")[..8], StateName = "Test", IsActive = true, CreatedAt = DateTime.UtcNow, Boundary = Square(-141.0, -40.5, -140.5, -40.0) };
        var b = new District { Id = Guid.NewGuid(), Name = "ZB " + Guid.NewGuid().ToString("N")[..8], StateName = "Test", IsActive = true, CreatedAt = DateTime.UtcNow, Boundary = Square(-140.5, -40.5, -140.0, -40.0) };
        await using (var seed = CreateContext())
        {
            seed.Districts.AddRange(a, b);
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var ctx = CreateContext();
            var repo = new DistrictRepository(ctx);
            Assert.Equal(b.Id, await OutingService.ResolveDistrictAsync(repo.FindActiveContainingAsync, OutingKinds.Event, -40.25, -140.25, -40.25, -140.75));
            Assert.Equal(a.Id, await OutingService.ResolveDistrictAsync(repo.FindActiveContainingAsync, OutingKinds.Plan, -40.25, -140.25, -40.25, -140.75));
            Assert.Equal(a.Id, await OutingService.ResolveDistrictAsync(repo.FindActiveContainingAsync, OutingKinds.Event, null, null, -40.25, -140.75));
        }
        finally
        {
            await using var clean = CreateContext();
            clean.Districts.RemoveRange(clean.Districts.Where(d => d.Id == a.Id || d.Id == b.Id));
            await clean.SaveChangesAsync();
        }
    }
}
