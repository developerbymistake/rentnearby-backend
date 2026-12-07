using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Outings;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// GET /trips/feed?kind=plan|event|ride|all&sort=new|start|popular&cityKey&districtId&from&to&who=A|M|F&near=true&around=true&days&cursor&limit. Seeker
// only. Events need cityKey (listed by that city's district; another district than the caller's own needs travel mode) or
// districtId (same rule); near needs cityKey (the centre) and Plus near me; all = plans and the events the caller may see, never
// refused. ride = bike rides of all India (or of one destination cityKey), soonest start first; sort start only, never
// districtId, near, around, from / to or days. around = "Near <City>" (kind=all + cityKey): the other catalog cities around it, free for everyone.
// days (kind=all, sort=start, no city) = only what starts before 00:00 IST of today + days, open-date plans left out.
// kind=all&sort=new = the Join a Trip "All" list: plans and rides of all India and the public events of the kind=event area of cityKey
// (no cityKey or no stored event city = none), newest created first; never near, around, from / to or days. It answers like kind=event.
// sort=popular and around page 20 at a time (a larger limit is accepted and served as 20). No text search on the server. The first page carries a weak ETag (304 on If-None-Match). One fixed-window
// read counter per user per minute (IReadLimiter: the per-instance bucket answers while Redis is down).
public static class TripFeedHandlers
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<IResult> Feed(
        ClaimsPrincipal principal, HttpContext http, OutingFeedReader reader, TimeProvider clock, CancellationToken ct,
        string? kind = null, long? cityKey = null, string? who = null, bool? near = null, string? cursor = null, int? limit = null,
        string? sort = null, string? districtId = null, string? from = null, string? to = null, bool? around = null, int? days = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var now = clock.GetUtcNow().UtcDateTime;
        var parsed = Parse(kind, cityKey, who, near, cursor, limit, sort, districtId, from, to, IstTime.TodayIst(now), around, days);
        if (parsed.BadCursor) return BuddyHttp.BadCursor();
        if (parsed.Field is { } field) return SocialHttp.Error(SocialErrorTypes.InvalidPlan, new { field });

        if (await SocialHttp.ReadLimitAsync(http, OutingRateLimits.FeedWindowKey(me, now), OutingRateLimits.FeedReadsPerMinute) is { } denied)
            return denied;

        var outcome = await reader.FeedAsync(me, parsed.Query!, ct);
        if (!outcome.Ok) return SocialHttp.Error(outcome.ErrorType!, outcome.ErrorData);
        var page = outcome.Page!;
        var firstPage = parsed.Query!.Cursor is null && parsed.Query.Position is null;
        if (!CarriesDistrict(parsed.Query)) return Answer(http, page, firstPage);
        return Answer(http, new EventFeedPageDto { Items = page.Items, NextCursor = page.NextCursor, District = outcome.District }, firstPage);
    }

    private static bool CarriesDistrict(FeedQuery q) => q.Kind == OutingKinds.Event || (q.Kind == FeedKinds.WireAll && q.Sort == FeedSorts.New);

    private static IResult Answer<T>(HttpContext http, T body, bool firstPage)
    {
        if (firstPage)
        {
            var etag = OutingEtag.For(JsonSerializer.Serialize(body, Json));
            if (OutingEtag.Apply(http, etag)) return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        return OkResponse(body);
    }

    public sealed record ParsedFeed(FeedQuery? Query, string? Field, bool BadCursor);

    // Pure: the query or the FIRST invalid field (kind, sort, cityKey, who, near, districtId, around, from, to, limit, cursor).
    // around = only with kind=all + cityKey, never with near, a district or sort=popular. A cursor of sort=popular is the
    // signed list cursor (members, feed time, id); every other cursor is the signed (time, id) one; either may come wrapped as
    // "m1~page~position" (FeedMerge), each part signed on its own. who = a
    // JoinGenders code; near = a Plus filter around cityKey; from / to = yyyy-MM-dd IST days of a city list (kind=all + cityKey,
    // both or none, to >= from, from >= today - SearchPastDays, at most SearchSpanDaysMax days). today = the IST day (tests).
    // A call without sort / districtId / from / to parses exactly as before.
    public static ParsedFeed Parse(
        string? kind, long? cityKey, string? who, bool? near, string? cursor, int? limit,
        string? sort = null, string? districtId = null, string? from = null, string? to = null, DateOnly? today = null,
        bool? around = null, int? days = null)
    {
        var all = kind == FeedKinds.WireAll;
        var k = all ? FeedKinds.WireAll : string.IsNullOrEmpty(kind) ? OutingKinds.Plan : OutingKinds.FromWire(kind);
        if (k is null) return Invalid("kind");

        string? s = null;
        if (!string.IsNullOrEmpty(sort))
        {
            if (!FeedSorts.All.Contains(sort)) return Invalid("sort");
            var allowed = k switch
            {
                OutingKinds.Plan => sort == FeedSorts.New,
                OutingKinds.Event or OutingKinds.Ride => sort == FeedSorts.Start,
                _ => sort == FeedSorts.Start || sort == FeedSorts.New || (sort == FeedSorts.Popular && cityKey is null),
            };
            if (!allowed) return Invalid("sort");
            s = sort;
        }
        if (all) s ??= FeedSorts.Start;
        var popular = s == FeedSorts.Popular;
        var newest = all && s == FeedSorts.New;

        if (cityKey is <= 0) return Invalid("cityKey");
        string? w = null;
        if (!string.IsNullOrEmpty(who))
        {
            if (who is not (JoinGenders.Anyone or JoinGenders.Men or JoinGenders.Women)) return Invalid("who");
            w = who;
        }
        var n = near == true;
        if (n && (all || k == OutingKinds.Ride)) return Invalid("near");

        Guid? district = null;
        if (!string.IsNullOrEmpty(districtId))
        {
            if (!Guid.TryParseExact(districtId, "D", out var d) || d == Guid.Empty || k != OutingKinds.Event || cityKey is not null)
                return Invalid("districtId");
            if (n) return Invalid("near");
            district = d;
        }
        if (n && cityKey is null) return Invalid("cityKey");
        if (k == OutingKinds.Event && cityKey is null && district is null) return Invalid("cityKey");

        var a = around == true;
        if (a && (!all || cityKey is null || n || popular || newest)) return Invalid("around");

        DateOnly? f = null, t = null;
        if (!string.IsNullOrEmpty(from) || !string.IsNullOrEmpty(to))
        {
            if (!all || cityKey is null || newest) return Invalid(!string.IsNullOrEmpty(from) ? "from" : "to");
            if (!TryDay(from, out var fd)) return Invalid("from");
            if (!TryDay(to, out var td)) return Invalid("to");
            var day = today ?? IstTime.TodayIst(DateTime.UtcNow);
            if (fd < day.AddDays(-OutingLimits.SearchPastDays)) return Invalid("from");
            if (td < fd || td.DayNumber - fd.DayNumber + 1 > OutingLimits.SearchSpanDaysMax) return Invalid("to");
            f = fd;
            t = td;
        }

        // days = "starting within N days": only the soonest list of everything.
        if (days is { } window && (window < 1 || window > OutingLimits.UpcomingDaysMax || !all || s != FeedSorts.Start
                                   || cityKey is not null || a))
            return Invalid("days");

        var max = popular ? OutingLimits.PopularPageMax : OutingLimits.PageMax;
        if (limit is < 1 || limit > max) return Invalid("limit");
        FeedCursor? c = null, position = null;
        string? sharedText = null;
        if (!string.IsNullOrEmpty(cursor) && !OutingFeedReader.TryReadCursors(cursor, popular, w, out c, out sharedText, out position))
            return new ParsedFeed(null, null, true);
        return new ParsedFeed(
            new FeedQuery(k, cityKey, w, n, c, sharedText, limit ?? OutingLimits.PageDefault, s, f, t, district, a, days, position),
            null, false);
    }

    private static ParsedFeed Invalid(string field) => new(null, field, false);

    private static bool TryDay(string? text, out DateOnly day)
        => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
}
