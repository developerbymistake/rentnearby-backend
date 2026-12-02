using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Interfaces;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.Perf;

public class AdminGeoProjectionTests
{
    public class DistrictRepoStub : DispatchProxy
    {
        public List<DistrictDto> Rows = [];
        public List<string> Calls = [];

        protected override object? Invoke(MethodInfo? m, object?[]? a)
        {
            if (m?.Name != nameof(IDistrictRepository.GetAllDtosAsync)) throw new NotSupportedException(m?.Name);
            Calls.Add(m.Name);
            return Task.FromResult(Rows.ToList());
        }
    }

    public class CityRepoStub : DispatchProxy
    {
        public List<CityDto> Rows = [];
        public List<string> Calls = [];
        public Guid? SeenDistrict;
        public int SeenLimit;

        protected override object? Invoke(MethodInfo? m, object?[]? a)
        {
            switch (m?.Name)
            {
                case nameof(ICityRepository.GetDtosByDistrictIdAsync):
                    Calls.Add(m.Name);
                    SeenDistrict = (Guid)a![0]!;
                    return Task.FromResult(Rows.ToList());
                case nameof(ICityRepository.GetDtosPageAsync):
                    Calls.Add(m.Name);
                    var after = (Guid?)a![0];
                    var limit = (int)a[1]!;
                    SeenLimit = limit;
                    return Task.FromResult(Rows.OrderBy(r => r.Id)
                        .Where(r => after == null || r.Id.CompareTo(after.Value) > 0).Take(limit).ToList());
                default:
                    throw new NotSupportedException(m?.Name);
            }
        }
    }

    public class UowStub : DispatchProxy
    {
        public IDistrictRepository? Districts;
        public ICityRepository? Cities;

        protected override object? Invoke(MethodInfo? m, object?[]? a) => m?.Name switch
        {
            "get_Districts" => Districts,
            "get_Cities" => Cities,
            _ => throw new NotSupportedException(m?.Name),
        };
    }

    private static (IUnitOfWork Uow, DistrictRepoStub D, CityRepoStub C) Uow()
    {
        var d = DispatchProxy.Create<IDistrictRepository, DistrictRepoStub>();
        var c = DispatchProxy.Create<ICityRepository, CityRepoStub>();
        var uow = DispatchProxy.Create<IUnitOfWork, UowStub>();
        ((UowStub)(object)uow).Districts = d;
        ((UowStub)(object)uow).Cities = c;
        return (uow, (DistrictRepoStub)(object)d, (CityRepoStub)(object)c);
    }

    private static readonly List<DistrictDto> Districts =
    [
        new() { Id = Guid.NewGuid(), Name = "Nainital", StateName = "Uttarakhand", IsActive = true, BusinessOnboardingEnabled = true },
        new() { Id = Guid.NewGuid(), Name = "Almora", StateName = "Uttarakhand", IsActive = false, BusinessOnboardingEnabled = false },
        new() { Id = Guid.NewGuid(), Name = "Kullu", StateName = "Himachal Pradesh", IsActive = true, BusinessOnboardingEnabled = false },
    ];

    private static List<CityDto> Cities(Guid districtId) =>
    [
        new() { Id = Guid.NewGuid(), DistrictId = districtId, Name = "Bhowali", Latitude = 29.38m, Longitude = 79.52m },
        new() { Id = Guid.NewGuid(), DistrictId = districtId, Name = "Haldwani", Latitude = 29.2183m, Longitude = 79.5130m },
        new() { Id = Guid.NewGuid(), DistrictId = districtId, Name = "Ramnagar", Latitude = null, Longitude = null },
    ];

    private static void AssertSame<T>(IEnumerable<T> expected, JsonElement data)
        => Assert.Equal(JsonSerializer.Serialize(expected), data.GetRawText());

    [Fact]
    public async Task GetDistricts_uses_projection_keeps_order_and_caches()
    {
        var (uow, d, _) = Uow();
        d.Rows = Districts;
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var (status, data, _) = CityFixture.Read(await AdminHandlers.GetDistricts(uow, cache));
        Assert.Equal(200, status);
        AssertSame(Districts, data);
        Assert.Equal([nameof(IDistrictRepository.GetAllDtosAsync)], d.Calls);

        var (status2, data2, _) = CityFixture.Read(await AdminHandlers.GetDistricts(uow, cache));
        Assert.Equal(200, status2);
        AssertSame(Districts, data2);
        Assert.Single(d.Calls);
    }

    [Fact]
    public async Task GetCities_by_district_uses_projection_keeps_order_and_caches()
    {
        var (uow, _, c) = Uow();
        var districtId = Guid.NewGuid();
        c.Rows = Cities(districtId);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var (status, data, _) = CityFixture.Read(await AdminHandlers.GetCities(districtId, uow, cache));
        Assert.Equal(200, status);
        AssertSame(c.Rows, data);
        Assert.Equal([nameof(ICityRepository.GetDtosByDistrictIdAsync)], c.Calls);
        Assert.Equal(districtId, c.SeenDistrict);
        Assert.True(cache.TryGetValue($"cities_{districtId}", out _));

        var (_, data2, _) = CityFixture.Read(await AdminHandlers.GetCities(districtId, uow, cache));
        AssertSame(c.Rows, data2);
        Assert.Single(c.Calls);
    }

    [Fact]
    public async Task Public_cities_without_district_is_400_and_reads_nothing()
    {
        var (uow, _, c) = Uow();
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var (status, _, _) = CityFixture.Read(await AdminHandlers.GetCities(null, uow, cache));
        Assert.Equal(400, status);
        Assert.Empty(c.Calls);
    }

    [Fact]
    public async Task Unknown_district_is_never_cached_and_known_district_is()
    {
        var (uow, _, c) = Uow();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var unknown = Guid.NewGuid();

        for (var i = 0; i < 3; i++)
        {
            var (status, data, _) = CityFixture.Read(await AdminHandlers.GetCities(unknown, uow, cache));
            Assert.Equal(200, status);
            Assert.Equal("[]", data.GetRawText());
        }
        Assert.False(cache.TryGetValue($"cities_{unknown}", out _));
        Assert.Equal(3, c.Calls.Count);

        var known = Guid.NewGuid();
        c.Rows = Cities(known);
        CityFixture.Read(await AdminHandlers.GetCities(known, uow, cache));
        Assert.True(cache.TryGetValue($"cities_{known}", out List<CityDto>? kept));
        Assert.Equal(["Bhowali", "Haldwani", "Ramnagar"], kept!.Select(x => x.Name));
    }

    private static IRateLimitService Allow() => new RentNearBy.Tests.Friends.CountingLimiter();

    private static System.Security.Claims.ClaimsPrincipal Admin()
        => new(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "t"));

    [Fact]
    public async Task Admin_cities_without_district_is_a_bounded_keyset_page_never_cached()
    {
        var (uow, _, c) = Uow();
        c.Rows = Enumerable.Range(0, 5).SelectMany(_ => Cities(Guid.NewGuid())).ToList();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var limiter = Allow();
        var admin = Admin();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();

        var seen = new List<Guid>();
        Guid? after = null;
        while (true)
        {
            var (status, data, _) = CityFixture.Read(await AdminHandlers.GetAdminCities(null, after, 4, admin, uow, cache, limiter, http));
            Assert.Equal(200, status);
            var page = JsonSerializer.Deserialize<List<CityDto>>(data.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            Assert.True(page.Count <= 4);
            seen.AddRange(page.Select(p => p.Id));
            if (page.Count < 4) break;
            after = page[^1].Id;
        }
        Assert.Equal(c.Rows.Select(r => r.Id).OrderBy(x => x), seen);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(0, ((MemoryCache)cache).Count);

        await AdminHandlers.GetAdminCities(null, null, 50_000, admin, uow, cache, limiter, http);
        Assert.Equal(AdminHandlers.AdminCityPageMax, c.SeenLimit);
        await AdminHandlers.GetAdminCities(null, null, 0, admin, uow, cache, limiter, http);
        Assert.Equal(1, c.SeenLimit);
        await AdminHandlers.GetAdminCities(null, null, null, admin, uow, cache, limiter, http);
        Assert.Equal(AdminHandlers.AdminCityPageDefault, c.SeenLimit);
    }

    [Fact]
    public async Task Admin_cities_with_district_shares_the_public_list_and_cache()
    {
        var (uow, _, c) = Uow();
        var districtId = Guid.NewGuid();
        c.Rows = Cities(districtId);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var (status, data, _) = CityFixture.Read(await AdminHandlers.GetAdminCities(districtId, null, null, Admin(), uow, cache, Allow(), new Microsoft.AspNetCore.Http.DefaultHttpContext()));
        Assert.Equal(200, status);
        AssertSame(c.Rows, data);
        CityFixture.Read(await AdminHandlers.GetCities(districtId, uow, cache));
        Assert.Equal([nameof(ICityRepository.GetDtosByDistrictIdAsync)], c.Calls);
    }

    [Fact]
    public async Task Admin_cities_page_is_rate_limited_per_admin()
    {
        var (uow, _, _) = Uow();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var limiter = Allow();
        var admin = Admin();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        for (var i = 0; i < AdminHandlers.AdminCityPagesPerMinute; i++)
            Assert.Equal(200, CityFixture.Read(await AdminHandlers.GetAdminCities(null, null, 10, admin, uow, cache, limiter, http)).Item1);
        Assert.Equal(429, CityFixture.Read(await AdminHandlers.GetAdminCities(null, null, 10, admin, uow, cache, limiter, http)).Item1);
        Assert.True(http.Response.Headers.ContainsKey("Retry-After"));
    }
}
