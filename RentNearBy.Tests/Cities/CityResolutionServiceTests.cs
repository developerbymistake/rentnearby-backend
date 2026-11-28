using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using NetTopologySuite.Geometries;
using RentNearBy.Api.Handlers;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Cities;

// Paths that never reach the database: a name match, no reverse answer, a blank place name.
public class CityResolutionServiceTests
{
    private sealed class Geo(ReverseGeocodeResult? reverse) : IGeocodingService
    {
        public Task<RentNearBy.Core.Interfaces.GeoPoint?> GeocodeAsync(string query) => Task.FromResult<RentNearBy.Core.Interfaces.GeoPoint?>(null);
        public Task<Geometry?> FetchDistrictBoundaryAsync(string districtName, string stateName) => Task.FromResult<Geometry?>(null);
        public Task<ReverseGeocodeResult?> ReverseGeocodeAsync(double lat, double lng) => Task.FromResult(reverse);
        public Task<List<GeoSearchCandidate>> SearchPlacesAsync(string query, int limit = 10) => Task.FromResult(new List<GeoSearchCandidate>());
    }

    private static readonly District Nainital = new() { Id = Guid.NewGuid(), Name = "Nainital", StateName = "Uttarakhand" };
    private static readonly City Area = new() { Id = Guid.NewGuid(), DistrictId = Nainital.Id, Name = "Kamalwaganja", Latitude = 29.24m, Longitude = 79.52m };
    private static readonly City Haldwani = new() { Id = Guid.NewGuid(), DistrictId = Nainital.Id, Name = "Haldwani", Latitude = 29.2183m, Longitude = 79.5130m };

    private static CityResolutionService Service(ReverseGeocodeResult? reverse)
        => new(null!, new Geo(reverse), new MemoryCache(new MemoryCacheOptions()));

    private static Task<(string? Address, City? City, bool Resolved)> Resolve(ReverseGeocodeResult? reverse)
        => Service(reverse).ResolveAddressAndCityAsync(Nainital, [Area, Haldwani], Area, 29.24, 79.52);

    [Fact]
    public async Task PlaceName_MatchingACity_IsResolved()
    {
        var (address, city, resolved) = await Resolve(new ReverseGeocodeResult("Kamalwaganja, Haldwani, Nainital, Uttarakhand", "Haldwani"));
        Assert.Same(Haldwani, city);
        Assert.True(resolved);
        Assert.Equal("Kamalwaganja, Haldwani, Nainital, Uttarakhand", address);
    }

    [Fact]
    public async Task NoReverseAnswer_FallsBackToNearest_NotResolved()
    {
        var (address, city, resolved) = await Resolve(null);
        Assert.Null(address);
        Assert.Same(Area, city);
        Assert.False(resolved);
    }

    [Fact]
    public async Task BlankPlaceName_KeepsAddress_FallsBackToNearest_NotResolved()
    {
        var (address, city, resolved) = await Resolve(new ReverseGeocodeResult("Kamalwaganja, Nainital, Uttarakhand", "  "));
        Assert.Equal("Kamalwaganja, Nainital, Uttarakhand", address);
        Assert.Same(Area, city);
        Assert.False(resolved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddressResponse_CarriesCityResolved(bool resolved)
    {
        var json = JsonSerializer.Serialize(
            LocationsHandlers.AddressResponse(Nainital, [Area, Haldwani], Haldwani.Id, "Haldwani, Nainital", resolved),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(resolved, root.GetProperty("cityResolved").GetBoolean());
        Assert.Equal(Haldwani.Id, root.GetProperty("nearestCityId").GetGuid());
        Assert.Equal("Haldwani, Nainital", root.GetProperty("address").GetString());
        Assert.Equal("Uttarakhand", root.GetProperty("district").GetProperty("stateName").GetString());
        Assert.Equal(2, root.GetProperty("cities").GetArrayLength());
    }
}
