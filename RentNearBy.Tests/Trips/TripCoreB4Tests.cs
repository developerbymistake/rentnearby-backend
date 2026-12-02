using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Trips;

// B4 trip core: saved guide step in progress, create rate limit and draft cap, covers from cached spot sets only.
public class TripCoreB4Tests
{

    // ---- RM-1: GuideStep






    // ---- create limits

    private static ClaimsPrincipal User(Guid id)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())], "test"));


    // ---- covers from cached spot sets only

    private sealed class Sp(IAtlasClient atlas, ITripSpotCache spots) : IServiceProvider
    {
        public object? GetService(Type t) => t == typeof(IAtlasClient) ? atlas : t == typeof(ITripSpotCache) ? spots : null;
    }

    private static AtlasCity City(long key) => new()
    {
        CityKey = key, Name = "City" + key.ToString("D4"), DistrictId = Guid.NewGuid(), DistrictName = "D", StateName = "Uttarakhand",
        Latitude = 30, Longitude = 78, Status = "Ready", SpotCount = 5, IsTripEnabled = true, UpdatedAt = DateTime.UtcNow,
    };

    private static CachedCitySpots SpotsWithImage(string url)
        => new() { Spots = [new TripSpotDto { Id = "s", Name = "s", ImageUrl = url, IsFeatured = true }] };

    private static TripCityCatalog CatalogOf(IAtlasClient atlas, ITripSpotCache spots)
        => new(Options.Create(new TripPlannerOptions { CityCatalogRevalidateSeconds = 300, CityCatalogPageSize = 100 }),
            new Sp(atlas, spots), NullLogger<TripCityCatalog>.Instance);

}
