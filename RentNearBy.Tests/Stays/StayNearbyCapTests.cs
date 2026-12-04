using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;
using RentNearBy.Tests.Integration.Journeys;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.Stays;

// F-02: the map nearby fetch is capped (nearest first) and the cache cell grows with the radius.
public class StayNearbyCapTests
{
    private static string Src(params string[] parts) => File.ReadAllText(Path.Combine([CompletionCounterGuardTests.Root(), .. parts]));

    [Theory]
    [InlineData(1, 3)]
    [InlineData(4.9, 3)]
    [InlineData(5, 2)]
    [InlineData(10, 2)]
    [InlineData(50, 2)]
    public void Cell_decimals_follow_the_radius(double radius, int decimals)
        => Assert.Equal(decimals, GeoCacheKey.NearbyDecimalsFor(radius));

    [Fact]
    public void Two_callers_500_m_apart_share_one_key_at_radius_10_but_not_at_radius_2()
    {
        var (lat, lng) = (29.2150, 79.5150);
        var other = (Lat: lat + 0.5 / 111.195, Lng: lng);

        var k10a = StayCache.AnyNearbyKey(null, 10, GeoCacheKey.Cell(lat, lng, GeoCacheKey.NearbyDecimalsFor(10)));
        var k10b = StayCache.AnyNearbyKey(null, 10, GeoCacheKey.Cell(other.Lat, other.Lng, GeoCacheKey.NearbyDecimalsFor(10)));
        Assert.Equal(k10a, k10b);

        var k2a = StayCache.AnyNearbyKey(null, 2, GeoCacheKey.Cell(lat, lng, GeoCacheKey.NearbyDecimalsFor(2)));
        var k2b = StayCache.AnyNearbyKey(null, 2, GeoCacheKey.Cell(other.Lat, other.Lng, GeoCacheKey.NearbyDecimalsFor(2)));
        Assert.NotEqual(k2a, k2b);
    }

    [Fact]
    public void Coarse_cell_refine_is_still_exact_for_every_caller_of_the_cell()
    {
        var cell = GeoCacheKey.Cell(29.2150, 79.5150, 2);
        var rnd = new Random(3);
        var all = Enumerable.Range(0, 400).Select(_ => new RentNearBy.Core.DTOs.Responses.StayNearbyDto
        {
            Id = Guid.NewGuid(),
            Latitude = (decimal)(cell.CenterLat + (rnd.NextDouble() * 2 - 1) * 0.15),
            Longitude = (decimal)(cell.CenterLng + (rnd.NextDouble() * 2 - 1) * 0.15),
        }).ToList();
        const double radius = 10;
        var candidates = all.Where(s => GeoMath.HaversineKm(cell.CenterLat, cell.CenterLng, (double)s.Latitude, (double)s.Longitude)
            <= GeoCacheKey.CandidateRadiusKm(cell, radius)).ToList();
        for (var i = 0; i < 20; i++)
        {
            var lat = cell.CenterLat + (rnd.NextDouble() - 0.5) * cell.Step;
            var lng = cell.CenterLng + (rnd.NextDouble() - 0.5) * cell.Step;
            var exact = all.Where(s => GeoMath.HaversineKm(lat, lng, (double)s.Latitude, (double)s.Longitude) <= radius).Select(s => s.Id).ToHashSet();
            var got = StayGeoRefine.WithinRadius(candidates, lat, lng, radius).Select(s => s.Id).ToHashSet();
            Assert.True(exact.SetEquals(got));
        }
    }

    [Fact]
    public void Candidate_sql_is_nearest_first_and_limited()
    {
        var sql = StayListingRepository.NearbySql(knn: true);
        Assert.Contains("<->", sql);
        Assert.Contains("LIMIT @limit::int4", sql);
        Assert.Contains("ST_DWithin(", sql);
        Assert.DoesNotContain("OFFSET", sql);
        Assert.Equal(300, StayLimits.NearbyCandidateMax);
    }

    [Fact]
    public void Map_call_sites_use_the_capped_candidates_and_no_unbounded_fetch_is_left()
    {
        var handlers = Src("RentNearBy.Api", "Handlers", "StayHandlers.cs");
        Assert.DoesNotContain("Stays.GetNearbyAsync(", handlers);
        Assert.Equal(4, handlers.Split("GetNearbyCandidatesAsync(").Length - 1);
        // Every candidate read passes the cap; the one other use only says whether a read was full (capped: true).
        Assert.Equal(4, handlers.Split("StayLimits.NearbyCandidateMax))").Length - 1);
        Assert.Contains("candidates.Count >= StayLimits.NearbyCandidateMax", handlers);
        Assert.Equal(5, handlers.Split("StayLimits.NearbyCandidateMax").Length - 1);
        Assert.Equal(2, handlers.Split("GeoCacheKey.NearbyDecimalsFor(radius)").Length - 1);

        var repo = Src("RentNearBy.Infrastructure", "Repositories", "StayListingRepository.cs");
        Assert.DoesNotContain("take > 0 ? take : null", repo);
        Assert.DoesNotContain("int take = 0", repo);
    }

    [Fact]
    public async Task Zero_take_or_cap_is_refused()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite()).Options);
        var repo = new StayListingRepository(db);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.GetNearbyAsync(29, 79, 5, null, null, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.GetNearbyCandidatesAsync(29, 79, 5, null, null, 0));
    }
}

// Needs RENTNEARBY_TEST_DB (PostGIS). Written, not run where the variable is unset.
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public class StayNearbyCapDbTests(TestDatabase db)
{
    private const double Lat = 29.2183, Lng = 79.5130;

    [IntegrationFact]
    public async Task Of_310_stays_in_the_circle_the_300_nearest_come_back()
    {
        await using var h = new JourneyHarness(db);
        var byKm = new List<(Guid Id, double Km)>();
        for (var i = 0; i < 310; i++)
        {
            var km = 0.01 * (i + 1);
            var id = await h.AddStayAsync(await h.AddStayOwnerAsync());
            await using var ctx = db.CreateContext();
            await ctx.StayListings.Where(s => s.Id == id).ExecuteUpdateAsync(x => x
                .SetProperty(s => s.Latitude, (decimal)(Lat + km / 111.195)).SetProperty(s => s.Longitude, (decimal)Lng));
            byKm.Add((id, km));
        }

        await using var read = db.CreateContext();
        var rows = (await new StayListingRepository(read).GetNearbyCandidatesAsync(Lat, Lng, 10, null, null, StayLimits.NearbyCandidateMax)).ToList();

        Assert.Equal(300, rows.Count);
        var expected = byKm.OrderBy(x => x.Km).Take(300).Select(x => x.Id).ToHashSet();
        Assert.True(expected.SetEquals(rows.Select(r => r.Id)));
    }

    [IntegrationFact]
    public async Task Keyset_pages_of_the_city_list_never_repeat_a_stay()
    {
        await using var h = new JourneyHarness(db);
        for (var i = 0; i < 12; i++)
        {
            var id = await h.AddStayAsync(await h.AddStayOwnerAsync());
            await using var ctx = db.CreateContext();
            await ctx.StayListings.Where(s => s.Id == id).ExecuteUpdateAsync(x => x
                .SetProperty(s => s.Latitude, (decimal)(Lat + 0.001 * i)).SetProperty(s => s.Longitude, (decimal)Lng));
        }
        await using var read = db.CreateContext();
        var repo = new StayListingRepository(read);
        var seen = new List<Guid>();
        StayNearCursor? after = null;
        while (true)
        {
            var page = (await repo.GetNearbyAsync(Lat, Lng, 5, null, null, 5, after)).ToList();
            seen.AddRange(page.Select(p => p.Id));
            if (page.Count < 5) break;
            after = StayNearCursor.Last(page);
        }
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.True(seen.Count >= 12);
    }
}
