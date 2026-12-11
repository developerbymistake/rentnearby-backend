using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Endpoints;
using RentNearBy.Api.Filters;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using GeoPoint = RentNearBy.Core.Interfaces.GeoPoint;

namespace RentNearBy.Tests.Cities;

public class LocationContextLimitTests
{
    [Fact]
    public async Task The_context_route_needs_a_user_and_answers_429_after_sixty_calls_a_minute()
    {
        long now = 0;
        var limiter = new InMemoryRateLimitService(() => now);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<IRateLimitService>(limiter);
        builder.Services.AddScoped<IUnitOfWork>(_ => throw new InvalidOperationException("not used"));
        builder.Services.AddScoped<ApplicationDbContext>(_ => throw new InvalidOperationException("not used"));
        builder.Services.AddMemoryCache();
        await using var app = builder.Build();
        app.MapGroup("/api/v1/locations").MapLocationsEndpoints();
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText!.EndsWith("context", StringComparison.Ordinal));

        Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());

        async Task<HttpContext> Call(Guid user)
        {
            var http = new DefaultHttpContext
            {
                RequestServices = app.Services,
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "test")),
                Response = { Body = new MemoryStream() },
            };
            // An out of range point ends in 400 before any database work.
            http.Request.QueryString = new QueryString("?lat=100&lng=0");
            await endpoint.RequestDelegate!(http);
            return http;
        }

        var me = Guid.NewGuid();
        for (var i = 0; i < LocationContextLimitFilter.MaxPerWindow; i++) Assert.Equal(400, (await Call(me)).Response.StatusCode);
        var denied = await Call(me);
        Assert.Equal(429, denied.Response.StatusCode);
        Assert.True(int.Parse(denied.Response.Headers["Retry-After"].ToString()) is > 0 and <= 60);
        Assert.Equal(400, (await Call(Guid.NewGuid())).Response.StatusCode);

        now = 60_001;
        Assert.Equal(400, (await Call(me)).Response.StatusCode);
    }

    private static readonly ReverseGeocodeResult Haldwani = new("Haldwani, Uttarakhand", "Haldwani");

    private static async Task<(ReverseGeocodeResult? Result, int Loads)> Read(
        Dictionary<string, string> store, string key, ReverseGeocodeResult? answer, bool broken = false)
    {
        var loads = 0;
        var result = await ReverseGeocodeCache.ReadThroughAsync(
            () => broken ? throw new TimeoutException() : Task.FromResult(store.TryGetValue(key, out var v) ? (RedisValue)v : RedisValue.Null),
            json =>
            {
                if (broken) throw new TimeoutException();
                store[key] = json;
                return Task.CompletedTask;
            },
            () => { loads++; return Task.FromResult(answer); });
        return (result, loads);
    }

    [Fact]
    public async Task A_found_address_is_loaded_once_then_served_from_the_cache()
    {
        var store = new Dictionary<string, string>();
        Assert.Equal((Haldwani, 1), await Read(store, "k", Haldwani));
        Assert.Equal((Haldwani, 0), await Read(store, "k", null));
    }

    [Fact]
    public async Task A_failed_lookup_is_never_stored()
    {
        var store = new Dictionary<string, string>();
        Assert.Equal((null, 1), await Read(store, "k", null));
        Assert.Empty(store);
    }

    [Fact]
    public async Task A_broken_redis_or_a_corrupt_value_still_answers()
    {
        Assert.Equal((Haldwani, 1), await Read([], "k", Haldwani, broken: true));
        Assert.Equal((Haldwani, 1), await Read(new() { ["k"] = "{oops" }, "k", Haldwani));
    }

    [Fact]
    public void The_key_is_the_point_at_three_decimals_inside_its_district()
    {
        var d = Guid.NewGuid();
        Assert.Equal($"geo:rev:{d:N}:29.218:79.513", ReverseGeocodeCache.Key(d, 29.21831, 79.51299));
        Assert.Equal(ReverseGeocodeCache.Key(d, 29.2181, 79.5132), ReverseGeocodeCache.Key(d, 29.2184, 79.5129));
        Assert.NotEqual(ReverseGeocodeCache.Key(d, 29.218, 79.513), ReverseGeocodeCache.Key(d, 29.219, 79.513));
        Assert.NotEqual(ReverseGeocodeCache.Key(d, 29.218, 79.513), ReverseGeocodeCache.Key(Guid.NewGuid(), 29.218, 79.513));
        Assert.Equal(TimeSpan.FromHours(24), ReverseGeocodeCache.Ttl);
    }

    public class Redis : DispatchProxy
    {
        public IDatabase Db = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method!.Name == nameof(IConnectionMultiplexer.GetDatabase) ? Db : throw new NotSupportedException(method.Name);
    }

    public class Store : DispatchProxy
    {
        public readonly Dictionary<string, RedisValue> Values = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var key = (string)(RedisKey)args![0]!;
            if (method!.Name == nameof(IDatabase.StringGetAsync))
                return Task.FromResult(Values.GetValueOrDefault(key, RedisValue.Null));
            if (method.Name == nameof(IDatabase.StringSetAsync))
            {
                Values[key] = (RedisValue)args[1]!;
                return Task.FromResult(true);
            }
            throw new NotSupportedException(method.Name);
        }
    }

    private sealed class Geocoder : IGeocodingService
    {
        public int Reverse;
        public Task<ReverseGeocodeResult?> ReverseGeocodeAsync(double lat, double lng) { Reverse++; return Task.FromResult<ReverseGeocodeResult?>(Haldwani); }
        public Task<GeoPoint?> GeocodeAsync(string query) => throw new NotSupportedException();
        public Task<NetTopologySuite.Geometries.Geometry?> FetchDistrictBoundaryAsync(string districtName, string stateName) => throw new NotSupportedException();
        public Task<List<GeoSearchCandidate>> SearchPlacesAsync(string query, int limit = 10) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_address_lookup_of_the_context_goes_through_the_cache()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite()).Options);
        var store = DispatchProxy.Create<IDatabase, Store>();
        var redis = DispatchProxy.Create<IConnectionMultiplexer, Redis>();
        ((Redis)redis).Db = store;
        var geocoder = new Geocoder();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var service = new CityResolutionService(db, geocoder, memory, redis);
        var district = new District { Id = Guid.NewGuid(), Name = "Nainital" };
        var city = new City { Id = Guid.NewGuid(), DistrictId = district.Id, Name = "Haldwani" };

        for (var i = 0; i < 3; i++)
        {
            var (address, found, resolved) = await service.ResolveAddressAndCityAsync(district, [city], null, 29.2183, 79.5130);
            Assert.Equal((Haldwani.DisplayName, city, true), (address, found, resolved));
        }
        Assert.Equal(1, geocoder.Reverse);
    }

    [Theory]
    [InlineData(null, "https://nominatim.developerbymistake.tech/")]
    [InlineData("  ", "https://nominatim.developerbymistake.tech/")]
    [InlineData("http://nominatim:8080", "http://nominatim:8080/")]
    [InlineData("http://proxy:80/nominatim/", "http://proxy/nominatim/")]
    public void The_geocoder_address_comes_from_configuration(string? configured, string expected)
        => Assert.Equal(expected, NominatimGeocodingService.BaseAddress(configured).AbsoluteUri);

    [Theory]
    [InlineData("nominatim:8080")]
    [InlineData("nominatim")]
    [InlineData("/search")]
    [InlineData("ftp://nominatim")]
    public void A_mistyped_geocoder_address_stops_the_start(string configured)
        => Assert.Throws<InvalidOperationException>(() => NominatimGeocodingService.BaseAddress(configured));
}
