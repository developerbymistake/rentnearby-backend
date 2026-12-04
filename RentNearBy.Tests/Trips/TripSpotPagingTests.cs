using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Tests.Trips;

// Spot pages: 20 per page whatever is asked, every category on every page, photo first fixed in the cache.
public class TripSpotPagingTests
{
    private const long Key = 210000001;

    private sealed class Catalog : ITripCityCatalog
    {
        public Task<TripCityCatalogSnapshot?> GetAsync(CancellationToken ct = default) => Task.FromResult<TripCityCatalogSnapshot?>(null);
        public Task<(bool Available, TripCityInfo? City)> FindAsync(long cityKey, CancellationToken ct = default)
            => Task.FromResult<(bool, TripCityInfo?)>((true, new TripCityInfo { CityKey = cityKey, Name = "Nainital" }));
        public Task InvalidateAsync() => Task.CompletedTask;
    }

    private sealed class Cache(CachedCitySpots value) : ITripSpotCache
    {
        public Task<CachedCitySpots?> GetAsync(long cityKey, CancellationToken ct = default) => Task.FromResult<CachedCitySpots?>(value);
        public Task InvalidateAsync(long cityKey) => Task.CompletedTask;
    }

    private static async Task<JsonElement> PageAsync(CachedCitySpots cached, string? cursor, int pageSize)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        var result = await TripHandlers.GetCitySpots(Key, new Catalog(), new Cache(cached),
            Options.Create(new TripPlannerOptions()), http, cursor, pageSize);
        await result.ExecuteAsync(http);
        return JsonDocument.Parse(((MemoryStream)http.Response.Body).ToArray()).RootElement.GetProperty("data").Clone();
    }

    [Fact]
    public async Task Forty_five_spots_walk_in_pages_of_20_and_every_page_names_every_category()
    {
        // The only "Lake" spot is on the last page.
        var cached = new CachedCitySpots
        {
            CityKey = Key, CityName = "Nainital", Status = TripSpotStatuses.Ready, FetchedAt = DateTime.UtcNow,
            Spots = Enumerable.Range(1, 45)
                .Select(i => new TripSpotDto { Id = $"wiki:{i}", Rank = i, Category = i == 45 ? "Lake" : "Temple" }).ToList(),
        };
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var data = await PageAsync(cached, cursor, 50);
            Assert.True(data.GetProperty("items").GetArrayLength() <= 20);
            Assert.Equal(["Temple", "Lake"], data.GetProperty("categories").EnumerateArray().Select(c => c.GetString()!));
            seen.AddRange(data.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("id").GetString()!));
            cursor = data.TryGetProperty("nextCursor", out var n) ? n.GetString() : null;
            pages++;
        } while (cursor != null && pages < 10);
        Assert.Equal(3, pages);
        Assert.Equal(cached.Spots.Select(s => s.Id), seen);
    }

    [Fact]
    public void Photos_come_first_only_inside_the_same_rank_and_the_order_is_stable()
    {
        var (spots, _) = TripSpotCache.Normalise(
        [
            new TripSpotDto { Id = "a", Rank = 1 },
            new TripSpotDto { Id = "b", Rank = 2 },
            new TripSpotDto { Id = "c", Rank = 2, Images = ["https://img/c.jpg"] },
            new TripSpotDto { Id = "d", Rank = 2 },
            new TripSpotDto { Id = "e", Rank = 2, ImageUrl = "https://img/e.jpg" },
            new TripSpotDto { Id = "f", Rank = 3, Images = ["https://img/f.jpg"] },
        ]);
        Assert.Equal(["a", "c", "e", "b", "d", "f"], spots.Select(s => s.Id));
    }
}
