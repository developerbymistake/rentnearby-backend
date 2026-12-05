using System.Security.Claims;
using System.Text.Json;
using FluentValidation;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Outings;
using StackExchange.Redis;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

// The Atlas city and spot catalog under /trips (kept as it was), the nearest-city lookup (a POST body: a device point never
// travels in a query string) and two answers other trip handlers share. Plans and events: Handlers/Trips/*.
public static class TripHandlers
{
    private const int MaxSpotsPageSize = ListPaging.PageSize;
    private const int MaxPage = 1000;
    private const int CitiesMaxPerWindow = 60;
    private static readonly TimeSpan CitiesWindow = TimeSpan.FromMinutes(1);
    private const int SupplyMaxPerWindow = 60;
    private static readonly TimeSpan SupplyWindow = TimeSpan.FromMinutes(1);
    private const int MaxCitiesPageSize = 200;
    private const int MaxCitySearchLength = 100;
    private const int MaxStateLength = 100;

    // Trip compaction: a request that needs removed data is refused (409 TripArchived); reads, mute, complete and delete still work.
    public static IResult TripArchivedResponse() => ConflictResponse(TripArchive.ArchivedMessage, TripErrorTypes.TripArchived);

    public static IResult LockRefusal(TripLockRefusal refusal)
        => ErrorResponse(refusal.StatusCode, refusal.Message, refusal.ErrorType, refusal.Data);

    private static IResult CityNotFound() => ErrorResponse(404, "City not found", TripErrorTypes.CityNotFound);

    private static IResult CitiesUnavailable()
        => ErrorResponse(503, "Cities are not available right now", TripErrorTypes.CitiesUnavailable);

    public static async Task<IResult> GetCities(
        ClaimsPrincipal principal, ITripCityCatalog catalog, IRateLimitService rateLimiter, IOptions<TripPlannerOptions> options,
        HttpContext httpContext, string? q = null, int page = 1, int pageSize = 0, bool popular = false, string? state = null)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (await CitiesRateLimitedAsync(userId, rateLimiter, httpContext) is { } limited) return limited;

        var pageNo = Math.Clamp(page, 1, MaxPage);
        var size = Math.Clamp(pageSize <= 0 ? options.Value.CitiesPageSize : pageSize, 1, MaxCitiesPageSize);
        var text = q?.Trim();
        if (text != null && text.Length > MaxCitySearchLength) return BadRequestResponse("Search text is too long", "BadRequest");
        var stateText = state?.Trim();
        if (stateText != null && stateText.Length > MaxStateLength) return BadRequestResponse("State is too long", "BadRequest");

        var snapshot = await catalog.GetAsync();
        if (snapshot == null) return CitiesUnavailable();

        // The cover count follows the background cover fill, so a client revalidating after it gets the new covers.
        var covers = snapshot.Cities.Count(c => c.CoverUrl != null);
        var etag = $"W/\"{snapshot.Version}.{snapshot.Format}.{covers}:{pageNo}:{size}\"";
        var unfiltered = string.IsNullOrEmpty(text) && !popular && string.IsNullOrEmpty(stateText);
        if (unfiltered)
        {
            httpContext.Response.Headers.ETag = etag;
            httpContext.Response.Headers.CacheControl = "private, max-age=60";
        }
        if (unfiltered && httpContext.Request.Headers.IfNoneMatch.ToString() == etag)
            return Results.StatusCode(StatusCodes.Status304NotModified);

        var matches = TripCityCatalog.FilterCities(snapshot.Cities, text, popular, stateText);
        var skip = (pageNo - 1) * size;
        return OkResponse(new TripCityPageDto
        {
            Items = matches.Skip(skip).Take(size).Select(ToCityDto).ToList(),
            HasMore = skip + size < matches.Count,
            Page = pageNo,
            PageSize = size,
            Version = snapshot.Version,
            Count = snapshot.Count,
            Stale = snapshot.IsStale,
        });
    }

    public static async Task<IResult> GetCitiesVersion(
        ClaimsPrincipal principal, ITripCityCatalog catalog, IRateLimitService rateLimiter, HttpContext httpContext,
        ITripMapPackService packs, IMapDiscoveryFeatureReader flag)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (await CitiesRateLimitedAsync(userId, rateLimiter, httpContext) is { } limited) return limited;

        var snapshot = await catalog.GetAsync();
        if (snapshot == null) return CitiesUnavailable();

        var packList = await packs.ListAsync(httpContext.RequestAborted);
        var mapDiscovery = await flag.IsEnabledAsync();

        // A pack or flag change must never hide behind a 304 of the city version.
        var packsKnown = packs.PacksKnown;
        var etag = $"W/\"{snapshot.Version}.{(packsKnown ? PacksTag(packList) : "u")}.{(mapDiscovery ? 1 : 0)}\"";
        httpContext.Response.Headers.ETag = etag;
        if (httpContext.Request.Headers.IfNoneMatch.ToString() == etag)
            return Results.StatusCode(StatusCodes.Status304NotModified);

        return OkResponse(new TripCityVersionDto
        {
            Version = snapshot.Version,
            Count = snapshot.Count,
            UpdatedAt = snapshot.UpdatedAt,
            Stale = snapshot.IsStale,
            Packs = packList.Select(TripMapPackInfoDto.From).ToList(),
            MapDiscovery = mapDiscovery,
            PacksKnown = packsKnown,
        });
    }

    // First 8 hex of SHA-256 over "stateId:version" joined by ';'; "0" when there is no pack.
    public static string PacksTag(IReadOnlyList<TripMapPackInfo> packs)
    {
        if (packs.Count == 0) return "0";
        var text = string.Join(';', packs.Select(p => $"{p.StateId:D}:{p.Version}"));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..8];
    }

    private static async Task<IResult?> CitiesRateLimitedAsync(Guid userId, IRateLimitService rateLimiter, HttpContext httpContext)
    {
        var rl = await rateLimiter.CheckAsync($"trip:cities:{userId}", CitiesMaxPerWindow, CitiesWindow);
        if (rl.IsAllowed) return null;
        httpContext.Response.Headers["Retry-After"] = ((int)(rl.RetryAfter ?? CitiesWindow).TotalSeconds).ToString();
        return TooManyRequestsResponse(httpContext);
    }

    public static async Task<IResult> GetCitySpots(
        long cityKey, ITripCityCatalog catalog, ITripSpotCache cache, IOptions<TripPlannerOptions> options,
        HttpContext httpContext, string? cursor = null, int pageSize = 0)
    {
        var size = Math.Clamp(pageSize <= 0 ? options.Value.SpotsPageSize : pageSize, 1, MaxSpotsPageSize);
        if (cityKey <= 0) return CityNotFound();

        var (available, city) = await catalog.FindAsync(cityKey);
        if (available && city == null) return CityNotFound();

        var cached = await cache.GetAsync(cityKey);
        if (cached == null)
            return ErrorResponse(503, "Places are not available right now", TripErrorTypes.SpotsUnavailable);

        var cityName = string.IsNullOrEmpty(cached.CityName) ? city?.Name ?? string.Empty : cached.CityName;
        if (cached.Status == TripSpotStatuses.NotReady)
            return OkResponse(EmptySpotsPage(cityName, cityKey));

        var offset = int.TryParse(cursor, out var value) ? Math.Max(0, value) : 0;
        if (cached.Status == TripSpotStatuses.Ready)
        {
            var etag = SpotsPageETag(cityKey, cached.FetchedAt, offset, size);
            httpContext.Response.Headers.ETag = etag;
            httpContext.Response.Headers.CacheControl = "private, no-cache";
            if (httpContext.Request.Headers.IfNoneMatch.ToString() == etag)
                return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        var total = cached.Spots.Count;
        var hasMore = offset + size < total;
        return OkResponse(new TripSpotsPageDto
        {
            Items = cached.Spots.Skip(offset).Take(size).ToList(),
            HasMore = hasMore,
            NextCursor = hasMore ? (offset + size).ToString() : null,
            Status = cached.Status,
            CityName = cityName,
            CityKey = cityKey,
            Total = total,
            GeneratedAt = cached.GeneratedAt,
            // From the whole cached list: a later page may hold the only spot of a category.
            Categories = cached.Spots.Select(s => s.Category).Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.Ordinal).ToList(),
        });
    }

    // FetchedAt, not GeneratedAt: it also moves on a delete or unassign in Atlas.
    public static string SpotsPageETag(long cityKey, DateTime fetchedAt, int offset, int size)
        => $"W/\"{cityKey}-{fetchedAt.Ticks}-{offset}-{size}\"";

    private const int SpotMaxPerWindow = 120;
    private static readonly TimeSpan SpotWindow = TimeSpan.FromMinutes(1);

    private static IResult SpotNotFound() => ErrorResponse(404, "Place not found", TripErrorTypes.SpotNotFound);

    // Served from the cached city blob only: no database, no Atlas call on a hit.
    public static async Task<IResult> GetCitySpot(
        long cityKey, string spotId, ClaimsPrincipal principal, ITripCityCatalog catalog, ITripSpotCache cache,
        IRateLimitService rateLimiter, HttpContext httpContext)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (await SpotRateLimitedAsync(userId, rateLimiter, httpContext) is { } limited) return limited;

        if (cityKey <= 0) return CityNotFound();
        if (string.IsNullOrWhiteSpace(spotId) || spotId.Length > TripSpotLimits.SpotIdMaxLength) return SpotNotFound();

        var (available, city) = await catalog.FindAsync(cityKey);
        if (available && city == null) return CityNotFound();

        var cached = await cache.GetAsync(cityKey);
        if (cached == null)
            return ErrorResponse(503, "Places are not available right now", TripErrorTypes.SpotsUnavailable);
        if (cached.Status == TripSpotStatuses.NotReady) return SpotNotFound();

        var spot = cached.Spots.Find(s => string.Equals(s.Id, spotId, StringComparison.Ordinal));
        if (spot == null) return SpotNotFound();

        if (cached.GeneratedAt is { } generatedAt)
        {
            var etag = SpotETag(cityKey, generatedAt);
            httpContext.Response.Headers.ETag = etag;
            if (httpContext.Request.Headers.IfNoneMatch.ToString() == etag)
                return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        if (cached.Status == TripSpotStatuses.Ready)
            httpContext.Response.Headers.CacheControl = "private, max-age=300";

        var gallery = cached.Galleries?.GetValueOrDefault(spot.Id) ?? [];
        return OkResponse(TripSpotDetailDto.From(spot, gallery, cityKey, cached.GeneratedAt));
    }

    public static string SpotETag(long cityKey, DateTime generatedAt)
    {
        var utc = generatedAt.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(generatedAt, DateTimeKind.Utc)
            : generatedAt.ToUniversalTime();
        return $"\"{cityKey}-{utc.Ticks}\"";
    }

    private static async Task<IResult?> SpotRateLimitedAsync(Guid userId, IRateLimitService rateLimiter, HttpContext httpContext)
    {
        var rl = await rateLimiter.CheckAsync($"trip:spot:{userId}", SpotMaxPerWindow, SpotWindow);
        if (rl.IsAllowed) return null;
        httpContext.Response.Headers["Retry-After"] = ((int)(rl.RetryAfter ?? SpotWindow).TotalSeconds).ToString();
        return TooManyRequestsResponse(httpContext);
    }

    // Stays accepting guests and day-rate drivers whose own nearest city is this city (same rule and same lists as the stay and taxi
    // city browse); counts cached per city and the global supply generation, so a stay or taxi change shows at once.
    public static async Task<IResult> GetCitySupply(
        long cityKey, ClaimsPrincipal principal, ICityResolver resolver, IUnitOfWork unitOfWork,
        IRateLimitService rateLimiter, IMemoryCache memory, IServiceProvider sp, HttpContext httpContext)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();

        var rl = await rateLimiter.CheckAsync($"trip:supply:{userId}", SupplyMaxPerWindow, SupplyWindow);
        if (!rl.IsAllowed)
        {
            httpContext.Response.Headers["Retry-After"] = ((int)(rl.RetryAfter ?? SupplyWindow).TotalSeconds).ToString();
            return TooManyRequestsResponse(httpContext);
        }
        if (cityKey <= 0) return CityNotFound();

        var pin = await resolver.FindAsync(cityKey);
        if (!pin.Available) return CitiesUnavailable();

        var redis = sp.GetService<IConnectionMultiplexer>();
        var tabs = await AppTabCache.GetAsync(unitOfWork, memory);
        if (pin.City is not { } city) return OkResponse(GatedSupply(new TripCitySupplyDto(), tabs));

        // The version is read before counting: a change during the count bumps it and this entry is never read.
        var version = await TripSupplyCache.AllVersionAsync(redis);
        var key = version == null ? null : TripSupplyCache.CityCountsKey(cityKey, version);
        if (key != null && await ReadSupplyAsync(redis, memory, key) is { } cached) return OkResponse(GatedSupply(cached, tabs));

        var stays = await CityListings.StaysAsync(unitOfWork.Stays, resolver, city, null);
        var taxis = await CityListings.TaxisAsync(unitOfWork.Taxis, resolver, city, true);
        var supply = new TripCitySupplyDto { Stays = stays.Items.Count, Drivers = taxis.Items.Count };

        if (key != null) await WriteSupplyValueAsync(redis, memory, key, JsonSerializer.Serialize(supply, TripJson.Options), TripSupplyCache.CountsTtl, supply);
        return OkResponse(GatedSupply(supply, tabs));
    }

    // A pin resolves to exactly one city: the single nearest live city within the guard. Resolver not available = 503.
    // The point is used once and never logged.
    public static async Task<IResult> NearestCity(
        NearestCityRequest request, IValidator<NearestCityRequest> validator, ClaimsPrincipal principal, ICityResolver resolver,
        IRateLimitService rateLimiter, HttpContext httpContext)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (!(await validator.ValidateAsync(request)).IsValid)
            return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldDevicePoint });

        var rl = await rateLimiter.CheckAsync($"trip:nearest:{userId}", SupplyMaxPerWindow, SupplyWindow);
        if (!rl.IsAllowed)
        {
            httpContext.Response.Headers["Retry-After"] = ((int)(rl.RetryAfter ?? SupplyWindow).TotalSeconds).ToString();
            return TooManyRequestsResponse(httpContext);
        }

        var pin = await resolver.ResolveAsync(request.Latitude, request.Longitude);
        if (!pin.Available) return SocialHttp.Error(SocialErrorTypes.CityCatalogUnavailable);
        return OkResponse(NearestDto(pin));
    }

    // The event "where" list: the live catalog cities inside the district of the device point. The point is used once and
    // never logged.
    public static async Task<IResult> DistrictCities(
        NearestCityRequest request, IValidator<NearestCityRequest> validator, ClaimsPrincipal principal, EventCityRule rule,
        IRateLimitService rateLimiter, HttpContext httpContext)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();
        if (!(await validator.ValidateAsync(request)).IsValid)
            return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = OutingFields.FieldDevicePoint });

        var rl = await rateLimiter.CheckAsync($"trip:district:{userId}", SupplyMaxPerWindow, SupplyWindow);
        if (!rl.IsAllowed)
        {
            httpContext.Response.Headers["Retry-After"] = ((int)(rl.RetryAfter ?? SupplyWindow).TotalSeconds).ToString();
            return TooManyRequestsResponse(httpContext);
        }

        var answer = await rule.OfPointAsync(request.Latitude, request.Longitude, httpContext.RequestAborted);
        if (!answer.Available) return SocialHttp.Error(SocialErrorTypes.CityCatalogUnavailable);
        return OkResponse(DistrictCitiesOf(answer));
    }

    public static DistrictCitiesDto DistrictCitiesOf(EventDistrictAnswer answer) => new()
    {
        District = answer.District?.Name,
        Items = answer.District?.Cities.Select(ToCityDto).ToList() ?? [],
    };

    public static NearestCityDto NearestDto(CityPin pin) => new()
    {
        Available = pin.Available,
        WithinGuard = pin.City != null,
        City = pin.City is { } c ? new CityRefDto { Key = c.CityKey, Name = c.Name, State = string.IsNullOrWhiteSpace(c.StateName) ? null : c.StateName } : null,
    };

    // The cache holds raw counts; an off tab reports none, so a tab flip needs no flush.
    public static TripCitySupplyDto GatedSupply(TripCitySupplyDto supply, IReadOnlyList<AppTabDto> tabs) => new()
    {
        DistrictId = supply.DistrictId,
        Stays = TabState.IsActive(tabs, AppTabKeys.Stays) ? supply.Stays : 0,
        Drivers = TabState.IsActive(tabs, AppTabKeys.Taxi) ? supply.Drivers : 0,
    };

    private static async Task<TripCitySupplyDto?> ReadSupplyAsync(IConnectionMultiplexer? redis, IMemoryCache memory, string key)
    {
        if (redis == null) return memory.TryGetValue(key, out TripCitySupplyDto? local) ? local : null;
        try
        {
            var value = await redis.GetDatabase().StringGetAsync(key);
            return value.IsNullOrEmpty ? null : JsonSerializer.Deserialize<TripCitySupplyDto>(value.ToString(), TripJson.Options);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or JsonException)
        {
            return null;
        }
    }

    // localValue: what the in-memory fallback keeps (the text itself when null).
    private static async Task WriteSupplyValueAsync(IConnectionMultiplexer? redis, IMemoryCache memory, string key, string text, TimeSpan ttl,
        object? localValue = null)
    {
        if (redis == null)
        {
            memory.Set(key, localValue ?? text, ttl);
            return;
        }
        try
        {
            await redis.GetDatabase().StringSetAsync(key, text, ttl);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            // Best effort: the next call resolves or counts again.
        }
    }

    private static TripSpotsPageDto EmptySpotsPage(string cityName, long cityKey) => new()
    {
        Items = new List<TripSpotDto>(),
        HasMore = false,
        NextCursor = null,
        Status = TripSpotStatuses.NotReady,
        CityName = cityName,
        CityKey = cityKey,
        Total = 0,
    };

    private static TripCityDto ToCityDto(TripCityInfo c) => new()
    {
        CityKey = c.CityKey,
        Name = c.Name,
        DistrictName = c.DistrictName,
        StateName = c.StateName,
        Latitude = c.Latitude,
        Longitude = c.Longitude,
        ImageUrl = c.ImageUrl,
        CoverUrl = c.CoverUrl ?? c.ImageUrl,
        IsPopularDestination = c.IsPopularDestination,
        Status = c.Status,
        SpotCount = c.SpotCount,
    };
}
