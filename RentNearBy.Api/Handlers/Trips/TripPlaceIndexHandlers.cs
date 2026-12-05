using System.Security.Claims;
using Microsoft.Net.Http.Headers;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// GET /trips/places/index: the place (spot) name index the app searches on the phone (PLAN.md 2.4). Raw JSON
// {version, spots: [[name, cityKey, category, spotId]]} (no envelope, like the map packs), gzip, ETag "<pack tag>:f2" (the
// row format, so a phone downloads again when it changes), 304 on match.
// 10 reads per user per minute. 503 while the packs are unknown or incomplete and there is no earlier build.
public static class TripPlaceIndexHandlers
{
    public const int MaxPerWindow = 10;
    public const string Format = "f2";
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private const string CacheControlValue = "private, no-cache";

    public static async Task<IResult> Index(
        ClaimsPrincipal principal, HttpContext http, ITripMapPackService packs, ITripPlaceIndexService index,
        IRateLimitService rateLimiter)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();

        var rl = await rateLimiter.CheckAsync($"trip:places:{userId}", MaxPerWindow, Window);
        if (!rl.IsAllowed)
        {
            http.Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling((rl.RetryAfter ?? Window).TotalSeconds)).ToString();
            return TooManyRequestsResponse(http);
        }

        var list = await packs.ListAsync(http.RequestAborted);
        if (!packs.PacksKnown) return Unavailable();

        var requestTags = http.Request.Headers.IfNoneMatch.ToString();
        var current = TripHandlers.PacksTag(list);
        // The client holds the current index: nothing is built or sent.
        if (TripMapPackHandlers.IfNoneMatches(requestTags, Etag(current))) return NotModified(http, Etag(current));

        var built = await index.GetAsync(current, list, http.RequestAborted);
        if (built is null) return Unavailable();

        // An earlier build keeps its own tag, so the client asks again until the current one exists.
        var etag = Etag(built.Version);
        if (TripMapPackHandlers.IfNoneMatches(requestTags, etag)) return NotModified(http, etag);

        SetHeaders(http, etag);
        if (TripMapPackHandlers.AcceptsGzip(http.Request.Headers.AcceptEncoding.ToString()))
        {
            http.Response.Headers.ContentEncoding = "gzip";
            return Results.Bytes(built.Gzip, "application/json");
        }
        return Results.Bytes(TripMapPackService.Gunzip(built.Gzip), "application/json");
    }

    private static string Etag(string tag) => $"\"{tag}:{Format}\"";

    private static void SetHeaders(HttpContext http, string etag)
    {
        http.Response.Headers.ETag = etag;
        http.Response.Headers.CacheControl = CacheControlValue;
        http.Response.Headers.Vary = HeaderNames.AcceptEncoding;
    }

    private static IResult NotModified(HttpContext http, string etag)
    {
        SetHeaders(http, etag);
        return Results.StatusCode(StatusCodes.Status304NotModified);
    }

    private static IResult Unavailable()
        => ErrorResponse(StatusCodes.Status503ServiceUnavailable, "Places are not available right now", TripErrorTypes.SpotsUnavailable);
}
