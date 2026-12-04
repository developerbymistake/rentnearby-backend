using System.Security.Claims;
using System.Text.Json;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// GET /trips/explore, /trips/next-up, /trips/destinations?limit&cursor, /trips/happening?cityKey. Seeker only. The feed read counter (60 per user
// per minute), a weak ETag over the answer (304 on If-None-Match), errors through SocialHttp.Error.
public static class TripExploreHandlers
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<IResult> Home(
        ClaimsPrincipal principal, HttpContext http, ExploreReader reader, TimeProvider clock, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await LimitAsync(http, me, clock) is { } denied) return denied;
        return Answer(http, await reader.HomeAsync(me, ct));
    }

    // The Home card: per user, never in the shared feed cache.
    public static async Task<IResult> NextUp(
        ClaimsPrincipal principal, HttpContext http, NextUpReader reader, TimeProvider clock, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await LimitAsync(http, me, clock) is { } denied) return denied;
        return Body(http, await reader.ReadAsync(me, ct));
    }

    public static async Task<IResult> Destinations(
        ClaimsPrincipal principal, HttpContext http, ExploreReader reader, TimeProvider clock, CancellationToken ct, int? limit = null,
        string? cursor = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (limit is < 1 or > OutingLimits.DestinationsMax) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = "limit" });
        if (!ListPaging.TryParse(cursor, DestinationRules.CursorList, out var after)) return BuddyHttp.BadCursor();
        if (await LimitAsync(http, me, clock) is { } denied) return denied;
        return Body(http, await reader.DestinationsAsync(me, limit ?? OutingLimits.DestinationsDefault, after, ct));
    }

    public static async Task<IResult> Happening(
        ClaimsPrincipal principal, HttpContext http, ExploreReader reader, TimeProvider clock, CancellationToken ct, long? cityKey = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (cityKey is <= 0) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field = "cityKey" });
        if (await LimitAsync(http, me, clock) is { } denied) return denied;
        return Answer(http, await reader.HappeningAsync(me, cityKey, ct));
    }

    private static Task<IResult?> LimitAsync(HttpContext http, Guid me, TimeProvider clock)
        => SocialHttp.ReadLimitAsync(http, OutingRateLimits.FeedWindowKey(me, clock.GetUtcNow().UtcDateTime), OutingRateLimits.FeedReadsPerMinute);

    private static IResult Answer<T>(HttpContext http, ExploreOutcome<T> outcome) where T : class
    {
        if (outcome.ErrorType == ExploreReader.NoUser) return UnauthorizedResponse();
        if (!outcome.Ok) return SocialHttp.Error(outcome.ErrorType!, outcome.ErrorData);
        return Body(http, outcome.Value!);
    }

    private static IResult Body<T>(HttpContext http, T body) where T : class
    {
        var etag = OutingEtag.For(JsonSerializer.Serialize(body, Json));
        if (OutingEtag.Apply(http, etag)) return Results.StatusCode(StatusCodes.Status304NotModified);
        return OkResponse(body);
    }
}
