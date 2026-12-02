using System.Security.Claims;
using System.Text.Json;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// GET /trips/feed?kind=plan|event&cityKey&who=A|M|F&near=true&cursor&limit. Seeker only. Events need cityKey (a city other
// than the caller's event city needs travel mode); near needs cityKey (the centre) and Plus near me. No text search on the
// server. The first page carries a weak ETag (304 on If-None-Match). One fixed-window read counter per user per minute (IReadLimiter: the
// per-instance bucket answers while Redis is down).
public static class TripFeedHandlers
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<IResult> Feed(
        ClaimsPrincipal principal, HttpContext http, OutingFeedReader reader, TimeProvider clock, CancellationToken ct,
        string? kind = null, long? cityKey = null, string? who = null, bool? near = null, string? cursor = null, int? limit = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var parsed = Parse(kind, cityKey, who, near, cursor, limit);
        if (parsed.BadCursor) return BuddyHttp.BadCursor();
        if (parsed.Field is { } field) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field });

        if (await SocialHttp.ReadLimitAsync(http, OutingRateLimits.FeedWindowKey(me, clock.GetUtcNow().UtcDateTime), OutingRateLimits.FeedReadsPerMinute) is { } denied)
            return denied;

        var outcome = await reader.FeedAsync(me, parsed.Query!, ct);
        if (!outcome.Ok) return SocialHttp.Error(outcome.ErrorType!, outcome.ErrorData);
        if (parsed.Query!.Cursor is null)
        {
            var etag = OutingEtag.For(JsonSerializer.Serialize(outcome.Page, Json));
            if (OutingEtag.Apply(http, etag)) return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        return OkResponse(outcome.Page!);
    }

    public sealed record ParsedFeed(FeedQuery? Query, string? Field, bool BadCursor);

    // Pure: the query or the first invalid field. who = a JoinGenders code; near = a Plus filter around cityKey.
    public static ParsedFeed Parse(string? kind, long? cityKey, string? who, bool? near, string? cursor, int? limit)
    {
        var k = string.IsNullOrEmpty(kind) ? OutingKinds.Plan : OutingKinds.FromWire(kind);
        if (k is null) return new ParsedFeed(null, "kind", false);
        if (cityKey is <= 0) return new ParsedFeed(null, "cityKey", false);
        string? w = null;
        if (!string.IsNullOrEmpty(who))
        {
            if (who is not (JoinGenders.Anyone or JoinGenders.Men or JoinGenders.Women)) return new ParsedFeed(null, "who", false);
            w = who;
        }
        var n = near == true;
        if ((k == OutingKinds.Event || n) && cityKey is null) return new ParsedFeed(null, "cityKey", false);
        if (limit is < 1 or > OutingLimits.PageMax) return new ParsedFeed(null, "limit", false);
        FeedCursor? c = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!KeysetCursor.TryRead(cursor, out var at, out var id, out var depth)) return new ParsedFeed(null, null, true);
            c = new FeedCursor(at, id, depth);
        }
        return new ParsedFeed(new FeedQuery(k, cityKey, w, n, c, c is null ? null : cursor, limit ?? OutingLimits.PageDefault), null, false);
    }
}
