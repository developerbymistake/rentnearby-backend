using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Paging;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Outings;

// GET /trips/feed?kind&sort&cityKey&districtId&from&to&who&near&around&cursor&limit. Shared id pages (OutingFeedCache, the same for every
// viewer) + ONE statement per page: cards joined to the owner and the viewer overlay (my member row, my latest request, no block
// with the owner or any member, LivePublic re-checked, the viewer's gender and event city). Only OutingSql.LivePublic rows ever
// enter a page, so a friends or private outing is never in a feed. No server text search; near me = catalog city keys.
// The viewer's own outings are in the lists too, as owner cards.
// Mixed pages (kind=all) carry plans for everybody and the events of the viewer's event scope; the scope is part of the key.
// Every card gets one cover URL (its first chosen place photo, else the city cover): one subquery of the overlay statement
// and in-process catalog reads, no statement per card.
public sealed class OutingFeedReader(
    ApplicationDbContext db, IServiceScopeFactory scopes, OutingFeedCache cache, ITripCityCatalog catalog, ISeekerLimits seekerLimits,
    IPaymentFeatureReader payment, OutingMetrics metrics, TimeProvider clock, IOutingLimitFacts facts, IOwnDistrict ownDistrict) : IExploreFeed
{
    public const int NearKeysMax = 40;

    private static readonly DateTime NewestAt = new(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid NewestId = new("ffffffff-ffff-ffff-ffff-ffffffffffff");
    private static readonly DateTime OldestAt = new(1, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string FeedRow = $"{OutingSql.LivePublic("t")}";

    // ---------------------------------------------------------------- id pages (the same for every viewer)

    private static readonly string PlansAllSql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Plan}' AND {FeedRow}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    // A literal 'F' so the planner can prove the partial predicate of ix_trips_feed_women.
    private static readonly string PlansWomenSql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Plan}' AND t."JoinGender" = '{JoinGenders.Women}' AND {FeedRow}
          AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    private static readonly string PlansCitySql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Plan}' AND t."CityKey" = @city AND {FeedRow}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    // Near me: one bounded index range per city key (ix_trips_feed_city_plans), merged; never a sort above take x keys rows.
    private static readonly string PlansNearSql = $"""
        SELECT x."Id", x."SortAt" FROM unnest(@keys) AS k(key)
        CROSS JOIN LATERAL (
          SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
          WHERE t."Kind" = '{OutingKinds.Plan}' AND t."CityKey" = k.key AND {FeedRow}
            AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."CreatedAt", t."Id") < (@at, @id)
          ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take) x
        ORDER BY x."SortAt" DESC, x."Id" DESC LIMIT @take
        """;

    // Events: soonest first (ix_trips_feed_city_events).
    private static readonly string EventsCitySql = $"""
        SELECT t."Id", t."EventAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Event}' AND t."CityKey" = @city AND {FeedRow}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."EventAt", t."Id") > (@at, @id)
        ORDER BY t."EventAt", t."Id" LIMIT @take
        """;

    private static readonly string EventsNearSql = $"""
        SELECT x."Id", x."SortAt" FROM unnest(@keys) AS k(key)
        CROSS JOIN LATERAL (
          SELECT t."Id", t."EventAt" AS "SortAt" FROM "Trips" t
          WHERE t."Kind" = '{OutingKinds.Event}' AND t."CityKey" = k.key AND {FeedRow}
            AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."EventAt", t."Id") > (@at, @id)
          ORDER BY t."EventAt", t."Id" LIMIT @take) x
        ORDER BY x."SortAt", x."Id" LIMIT @take
        """;

    // Explore home "Latest Events": events from anywhere, newest created first (ix_trips_feed_new_events). No city, scope or
    // gender term: the overlay decides what the viewer sees, like on every other list.
    private static readonly string EventsNewestSql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Event}' AND {FeedRow}
          AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    // Warm-up: the cities with the most live public events.
    private static readonly string TopEventCitiesSql = $"""
        SELECT t."CityKey" AS "Value" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Event}' AND {FeedRow}
        GROUP BY t."CityKey" ORDER BY count(*) DESC, t."CityKey" LIMIT @take
        """;

    // ---------------------------------------------------------------- mixed pages (plans and events by FeedAt)

    // Plans for everybody; events of the viewer's event scope (none, one city, all).
    private const string EventScopeSql = "(t.\"Kind\" = 'P' OR @allEvents OR t.\"CityKey\" = @eventCity)";

    // Soonest first from the start of the IST day (@at, @id = that instant and the empty id on the first page; ix_trips_feed_at).
    private static readonly string AllByStartSql = $"""
        SELECT t."Id", t."FeedAt" AS "SortAt" FROM "Trips" t
        WHERE {FeedRow} AND {EventScopeSql}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."FeedAt", t."Id") > (@at, @id)
        ORDER BY t."FeedAt", t."Id" LIMIT @take
        """;

    // AllByStart cut at 00:00 IST of today + days; open-date (rough window) plans have no start day and are left out.
    private static readonly string AllByStartWithinSql = $"""
        SELECT t."Id", t."FeedAt" AS "SortAt" FROM "Trips" t
        WHERE {FeedRow} AND {EventScopeSql}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."FeedAt", t."Id") > (@at, @id)
          AND t."FeedAt" < @until AND t."DateMode" IS DISTINCT FROM '{OutingDateModes.Rough}'
        ORDER BY t."FeedAt", t."Id" LIMIT @take
        """;

    // The most-members list has two parts. Joined: most members, then soonest (ix_trips_feed_popular, the literal > 0 proves
    // its predicate). New: nobody joined yet, newest created first (ix_trips_feed_new); its rows report 0 members and their
    // creation time, so a cursor with 0 members is a position in the second part.
    private static readonly string PopularJoinedBranch = $"""
        (SELECT t."Id", t."FeedAt" AS "SortAt", t."MemberCount" AS "Members" FROM "Trips" t
          WHERE t."MemberCount" > 0 AND {FeedRow} AND {EventScopeSql}
            AND (@who::text IS NULL OR t."JoinGender" = @who)
          ORDER BY t."MemberCount" DESC, t."FeedAt", t."Id" LIMIT @take)
        """;

    private static readonly string PopularNewBranch = $"""
        (SELECT t."Id", t."CreatedAt" AS "SortAt", 0::smallint AS "Members" FROM "Trips" t
          WHERE t."MemberCount" = 0 AND {FeedRow} AND {EventScopeSql}
            AND (@who::text IS NULL OR t."JoinGender" = @who)
          ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take)
        """;

    // Joined rows (members > 0) before new rows (0); each part keeps its own order.
    private const string PopularOrder = """
        ORDER BY x."Members" DESC,
          CASE WHEN x."Members" > 0 THEN x."SortAt" END, CASE WHEN x."Members" > 0 THEN x."Id" END,
          x."SortAt" DESC, x."Id" DESC
        LIMIT @take
        """;

    // The first page: one statement whatever the split between the two parts.
    private static readonly string AllPopularSql = $"""
        SELECT x."Id", x."SortAt", x."Members" FROM (
          {PopularJoinedBranch}
          UNION ALL
          {PopularNewBranch}) x
        {PopularOrder}
        """;

    // The pages after (@m > 0 members, @at, @id): two ranges of the same index, never an OR across them (the rest of the rows
    // with @m members, then the rows with fewer), then the new part from its top.
    private static readonly string AllPopularAfterSql = $"""
        SELECT x."Id", x."SortAt", x."Members" FROM (
          (SELECT t."Id", t."FeedAt" AS "SortAt", t."MemberCount" AS "Members" FROM "Trips" t
           WHERE t."MemberCount" > 0 AND t."MemberCount" = @m AND (t."FeedAt", t."Id") > (@at, @id)
             AND {FeedRow} AND {EventScopeSql} AND (@who::text IS NULL OR t."JoinGender" = @who)
           ORDER BY t."MemberCount" DESC, t."FeedAt", t."Id" LIMIT @take)
          UNION ALL
          (SELECT t."Id", t."FeedAt" AS "SortAt", t."MemberCount" AS "Members" FROM "Trips" t
           WHERE t."MemberCount" > 0 AND t."MemberCount" < @m
             AND {FeedRow} AND {EventScopeSql} AND (@who::text IS NULL OR t."JoinGender" = @who)
           ORDER BY t."MemberCount" DESC, t."FeedAt", t."Id" LIMIT @take)
          UNION ALL
          {PopularNewBranch}) x
        {PopularOrder}
        """;

    // The pages inside the new part (the cursor has 0 members).
    private static readonly string AllPopularNewSql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt", 0::smallint AS "Members" FROM "Trips" t
        WHERE t."MemberCount" = 0 AND {FeedRow} AND {EventScopeSql}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    // "Near <City>": one bounded range of ix_trips_feed_city_at per other city around it, merged. Plans of every key, events
    // only of the keys in @eventKeys (the viewer's event scope inside the events radius).
    private static readonly string AllKeysSql = $"""
        SELECT x."Id", x."SortAt" FROM unnest(@keys) AS k(key)
        CROSS JOIN LATERAL (
          SELECT t."Id", t."FeedAt" AS "SortAt" FROM "Trips" t
          WHERE t."CityKey" = k.key AND {FeedRow}
            AND (t."Kind" = '{OutingKinds.Plan}' OR k.key = ANY(@eventKeys))
            AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."FeedAt", t."Id") > (@at, @id)
          ORDER BY t."FeedAt", t."Id" LIMIT @take) x
        ORDER BY x."SortAt", x."Id" LIMIT @take
        """;

    // The same inside [from, to], with the date rule of AllCityDatesSql.
    private static readonly string AllKeysDatesSql = $"""
        SELECT x."Id", x."SortAt" FROM unnest(@keys) AS k(key)
        CROSS JOIN LATERAL (
          SELECT t."Id", t."FeedAt" AS "SortAt" FROM "Trips" t
          WHERE t."CityKey" = k.key AND {FeedRow}
            AND (t."Kind" = '{OutingKinds.Plan}' OR k.key = ANY(@eventKeys))
            AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."FeedAt", t."Id") > (@at, @id)
            AND ((t."Kind" = '{OutingKinds.Plan}' AND t."DateMode" = '{OutingDateModes.Exact}' AND t."StartDate" <= @to AND t."EndDate" >= @from)
              OR (t."Kind" = '{OutingKinds.Plan}' AND t."DateMode" = '{OutingDateModes.Rough}' AND t."WindowUntil" >= @from)
              OR (t."Kind" = '{OutingKinds.Event}' AND t."FeedAt" >= @fromAt AND t."FeedAt" < @toAt))
          ORDER BY t."FeedAt", t."Id" LIMIT @take) x
        ORDER BY x."SortAt", x."Id" LIMIT @take
        """;

    // One city, soonest first (ix_trips_feed_city_at).
    private static readonly string AllCitySql = $"""
        SELECT t."Id", t."FeedAt" AS "SortAt" FROM "Trips" t
        WHERE t."CityKey" = @city AND {FeedRow} AND {EventScopeSql}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."FeedAt", t."Id") > (@at, @id)
        ORDER BY t."FeedAt", t."Id" LIMIT @take
        """;

    // One city inside [from, to]: an exact plan that overlaps, a rough plan whose window is still open on from, an event on an IST
    // day inside (@fromAt, @toAt = 00:00 IST of from and of the day after to). Every column is in the index INCLUDE.
    private static readonly string AllCityDatesSql = $"""
        SELECT t."Id", t."FeedAt" AS "SortAt" FROM "Trips" t
        WHERE t."CityKey" = @city AND {FeedRow} AND {EventScopeSql}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."FeedAt", t."Id") > (@at, @id)
          AND ((t."Kind" = '{OutingKinds.Plan}' AND t."DateMode" = '{OutingDateModes.Exact}' AND t."StartDate" <= @to AND t."EndDate" >= @from)
            OR (t."Kind" = '{OutingKinds.Plan}' AND t."DateMode" = '{OutingDateModes.Rough}' AND t."WindowUntil" >= @from)
            OR (t."Kind" = '{OutingKinds.Event}' AND t."FeedAt" >= @fromAt AND t."FeedAt" < @toAt))
        ORDER BY t."FeedAt", t."Id" LIMIT @take
        """;

    // Events of one district, soonest first (ix_trips_feed_district_events).
    private static readonly string EventsDistrictSql = $"""
        SELECT t."Id", t."EventAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Event}' AND t."DistrictId" = @district AND t."DistrictId" IS NOT NULL AND {FeedRow}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."EventAt", t."Id") > (@at, @id)
        ORDER BY t."EventAt", t."Id" LIMIT @take
        """;

    // Warm-up: the districts with the most live public events.
    private static readonly string TopEventDistrictsSql = $"""
        SELECT t."DistrictId" AS "Value" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Event}' AND t."DistrictId" IS NOT NULL AND {FeedRow}
        GROUP BY t."DistrictId" ORDER BY count(*) DESC, t."DistrictId" LIMIT @take
        """;

    // ---------------------------------------------------------------- the one statement per page

    // Always one row: the viewer columns, then the card columns (all null when no id survives the overlay).
    public static readonly string OverlaySql = $"""
        SELECT v."UserId" AS "ViewerId", v."Gender" AS "ViewerGender", v."GenderReviewAt" AS "ViewerReviewAt",
               v."EventCityKey" AS "ViewerEventCityKey",
               c.*
        FROM (SELECT 1) one
        LEFT JOIN "UserProfiles" v ON v."UserId" = @me
        LEFT JOIN LATERAL (
          SELECT i.ord AS "Ord", t."Id" AS "TripId", t."Kind", t."Title", t."CityKey", t."CityName", t."StateName", t."DateMode",
                 t."StartDate", t."EndDate", t."WindowMonths", t."WindowUntil", t."EventAt", t."PlaceName", t."Seats", t."MemberCount",
                 t."JoinGender", t."State", t."CreatedAt",
                 (SELECT p."ImageUrl" FROM "TripPlaces" p WHERE p."TripId" = t."Id" AND p."ImageUrl" IS NOT NULL
                   ORDER BY COALESCE(t."PlaceRef" = '{OutingFields.SpotRefPrefix}' || p."SpotId", false) DESC, p."Position", p."Id"
                   LIMIT 1) AS "PlaceImage",
                 t."PlaceRef", COALESCE({OutingSql.IsOwner("t", "@me")}, false) AS "IsOwner",
                 o."Id" AS "OwnerId", COALESCE(o."Name", '') AS "OwnerName", o."ProfilePhotoUrl" AS "OwnerPhoto",
                 o."CompletedTripsCount" AS "OwnerTrips", op."HomeCityName" AS "OwnerHomeCity", op."BirthYear" AS "OwnerBirthYear",
                 op."BirthMonth" AS "OwnerBirthMonth", op."LastActiveDate" AS "OwnerLastActive",
                 {ActiveLines.PlusBadgeSql("o.\"Id\"", "op")} AS "OwnerPlus",
                 m."Status" AS "MyMember", (m."Status" = '{TripMemberStatuses.Invited}' AND m."InviteExpiresAt" > now()) AS "MyInviteLive",
                 rq."Status" AS "MyRequest", rq."DecidedAt" AS "MyRequestDecidedAt",
                 ((SELECT count(*) FROM (SELECT 1 FROM "TripJoinRequests" w WHERE w."TripId" = t."Id"
                     AND w."Status" = '{JoinRequestStatuses.Waiting}' LIMIT {OutingLimits.PendingRequestsMax}) wl)
                   >= {OutingLimits.PendingRequestsMax}) AS "RequestsFull"
          FROM unnest(@ids) WITH ORDINALITY AS i(id, ord)
          JOIN "Trips" t ON t."Id" = i.id
          JOIN "Users" o ON o."Id" = t."OwnerUserId" AND o."IsActive" AND o."RoleId" = {TravellerOnly.SeekerRoleSql}
          LEFT JOIN "UserProfiles" op ON op."UserId" = o."Id"
          LEFT JOIN "TripMembers" m ON m."TripId" = t."Id" AND m."UserId" = @me
          LEFT JOIN LATERAL (
            SELECT r."Status", r."DecidedAt" FROM "TripJoinRequests" r
            WHERE r."TripId" = t."Id" AND r."RequesterId" = @me ORDER BY r."CreatedAt" DESC LIMIT 1) rq ON TRUE
          WHERE {OutingSql.LivePublic("t")}
            AND ({OutingSql.IsOwner("t", "@me")}
              OR ({OutingSql.NotBlocked("t", "@me")} AND {OutingSql.NoBlockWithMembers("t", "@me")}))
        ) c ON TRUE
        ORDER BY c."Ord"
        """;

    public async Task<FeedOutcome> FeedAsync(Guid me, FeedQuery query, CancellationToken ct = default)
    {
        if (query.Kind == FeedKinds.WireAll || query.DistrictId is not null) return await NewShapeAsync(me, query, ct);

        var started = clock.GetTimestamp();
        var cursor = query.Cursor;
        var depth = cursor?.Depth ?? 1;
        var limit = query.Limit;

        IReadOnlyList<long> nearKeys = [];
        if (query.Near)
        {
            var limits = await seekerLimits.GetAsync(me, ct);
            if (!limits.NearMe) return FeedOutcome.Plus(PlusFeatures.NearMe, limits);
            var keys = await NearKeysAsync(query.CityKey!.Value, query.Kind, ct);
            if (keys is null) return FeedOutcome.Fail(SocialErrorTypes.CityCatalogUnavailable);
            nearKeys = keys;
        }

        // The event gate is decided before any page load: a refused viewer costs the head statement only.
        if (query.Kind == OutingKinds.Event)
        {
            var head = await facts.HeadAsync(me, ct);
            if (head?.Profile?.EventCityKey is not { } home) return FeedOutcome.Fail(SocialErrorTypes.LocationRequired);
            if (home != query.CityKey)
            {
                var limits = seekerLimits.ComputeFrom(head);
                if (!limits.TravelMode) return FeedOutcome.Plus(PlusFeatures.TravelMode, limits);
            }
        }

        var spec = FeedPageSpec.Of(query, nearKeys);
        var cacheable = depth <= OutingLimits.CachedFeedPages && limit == OutingLimits.PageDefault;
        var key = OutingFeedKeys.Page(query.Kind, spec.Scope, query.Who, query.CursorText, limit);
        var page = await cache.GetAsync(key, cacheable, _ => LoadPageAsync(spec, cursor, depth, limit), ct);

        var rows = await OverlayRowsAsync(me, page.Ids, ct);
        var viewer = rows.Count > 0 ? rows[0] : new OverlayRow();

        var items = await CardsOfAsync(rows, viewer);
        metrics.FeedServed(clock.GetElapsedTime(started), items.Count, page.Ids.Count);
        return FeedOutcome.Success(new PageDto<OutingCardDto> { Items = items, NextCursor = page.NextCursor });
    }

    // kind=all (AllByStart, AllPopular, AllCity) and kind=event&districtId (EventsDistrict). A mixed list never refuses: the
    // viewer's event scope only decides which events it carries. The viewer row is the ONE head statement of the request.
    private async Task<FeedOutcome> NewShapeAsync(Guid me, FeedQuery query, CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        FeedPageSpec spec;
        if (query.DistrictId is { } districtId)
        {
            if (await DistrictGateAsync(me, districtId, ct) is { } refused) return refused;
            spec = FeedPageSpec.District(districtId, query.Who);
        }
        else if (query.Around)
        {
            // The catalog decides the cities before any statement: an unknown city or nothing around it is an empty page.
            var snapshot = await catalog.GetAsync(ct);
            if (snapshot is null) return FeedOutcome.Fail(SocialErrorTypes.CityCatalogUnavailable);
            var (planKeys, eventKeys) = AroundKeys(query.CityKey!.Value, snapshot.Cities);
            if (planKeys.Count == 0) return FeedOutcome.Success(new PageDto<OutingCardDto>());
            spec = FeedPageSpec.Around(query, await ViewerEventsAsync(me, ct), planKeys, eventKeys);
        }
        else
        {
            spec = FeedPageSpec.Mixed(query, await ViewerEventsAsync(me, ct));
        }
        var (items, page) = await PageCardsAsync(me, spec, query.Who, query.Cursor, query.CursorText, query.Limit, ct);
        metrics.FeedServed(clock.GetElapsedTime(started), items.Count, page.Ids.Count);
        return FeedOutcome.Success(new PageDto<OutingCardDto> { Items = items, NextCursor = page.NextCursor });
    }

    // The events the viewer may see (the one head statement of a mixed request).
    private async Task<EventScope> ViewerEventsAsync(Guid me, CancellationToken ct)
    {
        var head = await facts.HeadAsync(me, ct);
        var travelMode = head is not null && seekerLimits.ComputeFrom(head).TravelMode;
        return EventScope.Of(head?.Profile?.EventCityKey, travelMode);
    }

    // Own district (the SERVER-written UserProfiles.OwnDistrictId, never the phone-sent one) = open; another one needs Travel mode.
    private async Task<FeedOutcome?> DistrictGateAsync(Guid me, Guid districtId, CancellationToken ct)
    {
        if (await ownDistrict.FindActiveAsync(districtId, ct) is null)
            return FeedOutcome.Fail(SocialErrorTypes.InvalidArea, new { field = "districtId" });
        var head = await facts.HeadAsync(me, ct);
        var limits = head is null ? await seekerLimits.GetAsync(me, ct) : seekerLimits.ComputeFrom(head);
        if (limits.TravelMode) return null;
        var own = await ownDistrict.OfViewerAsync(head?.Profile?.OwnDistrictId, ct);
        if (!own.Found) return FeedOutcome.Fail(SocialErrorTypes.LocationRequired);
        return own.District!.Id == districtId ? null : FeedOutcome.Plus(PlusFeatures.TravelMode, limits);
    }

    // ---------------------------------------------------------------- IExploreFeed (Explore and What's Happening)

    public async Task<IReadOnlyList<Guid>> RailIdsAsync(string sort, EventScope scope, int take, CancellationToken ct = default)
    {
        var spec = sort switch
        {
            FeedSorts.Popular => FeedPageSpec.Popular(scope, null),
            FeedSorts.Start => FeedPageSpec.ByStart(scope, null, OutingLimits.UpcomingDays),
            _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "A rail is popular or start."),
        };
        var page = await cache.GetAsync(spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault), true,
            _ => LoadPageAsync(spec, null, 1, OutingLimits.PageDefault), ct);
        return page.Ids.Take(Math.Max(0, take)).ToList();
    }

    public async Task<IReadOnlyList<Guid>> LatestEventIdsAsync(CancellationToken ct = default)
    {
        var spec = FeedPageSpec.LatestEvents;
        var page = await cache.GetAsync(spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault), true,
            _ => LoadPageAsync(spec, null, 1, OutingLimits.PageDefault), ct);
        return page.Ids;
    }

    public async Task<IReadOnlyList<OutingCardDto>> CardsAsync(Guid me, IReadOnlyList<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return [];
        var rows = await OverlayRowsAsync(me, ids, ct);
        return await CardsOfAsync(rows, rows.Count > 0 ? rows[0] : new OverlayRow());
    }

    public async Task<PageDto<OutingCardDto>> DistrictEventsAsync(Guid me, Guid districtId, string? cursor, int limit, CancellationToken ct = default)
    {
        FeedCursor? c = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!KeysetCursor.TryRead(cursor, out var at, out var id, out var depth)) throw new ArgumentException("Not a feed cursor.", nameof(cursor));
            c = new FeedCursor(at, id, depth);
        }
        var (items, page) = await PageCardsAsync(me, FeedPageSpec.District(districtId, null), null, c, c is null ? null : cursor, limit, ct);
        return new PageDto<OutingCardDto> { Items = items, NextCursor = page.NextCursor };
    }

    // Shared id page (a dated page: single flight only, never stored) + ONE overlay statement (none for an empty page).
    private async Task<(List<OutingCardDto> Items, FeedIdPage Page)> PageCardsAsync(
        Guid me, FeedPageSpec spec, string? who, FeedCursor? cursor, string? cursorText, int limit, CancellationToken ct)
    {
        var depth = cursor?.Depth ?? 1;
        // The see-all of the popular rail and "Near <City>" serve 20 at most whatever was asked.
        if (spec.Shape is FeedShape.AllPopular or FeedShape.AllAround) limit = ListPaging.Size(limit);
        var key = spec.Key(FeedKinds.WireAll, who, cursorText, limit);
        var page = await cache.GetAsync(key, Cacheable(spec, depth, limit), _ => LoadPageAsync(spec, cursor, depth, limit), ct);
        if (page.Ids.Count == 0) return ([], page);
        var rows = await OverlayRowsAsync(me, page.Ids, ct);
        return (await CardsOfAsync(rows, rows.Count > 0 ? rows[0] : new OverlayRow()), page);
    }

    // A popular page of any limit is a bounded key of its own (signed cursors only, depths 1..CachedFeedPages).
    public static bool Cacheable(FeedPageSpec spec, int depth, int limit)
        => depth <= OutingLimits.CachedFeedPages && !spec.HasDates
           && (limit == OutingLimits.PageDefault || spec.Shape == FeedShape.AllPopular);

    private Task<List<OverlayRow>> OverlayRowsAsync(Guid me, IReadOnlyList<Guid> ids, CancellationToken ct)
        => db.Database.SqlQueryRaw<OverlayRow>(OverlaySql,
            Uuid("me", me), new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids.ToArray() })
            .ToListAsync(ct);

    private async Task<List<OutingCardDto>> CardsOfAsync(List<OverlayRow> rows, OverlayRow viewer)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var today = IstTime.TodayIst(now);
        var paymentOn = (await payment.GetAsync()).Enabled;
        var cards = new List<OutingCardDto>(rows.Count);
        var catalogUp = true;
        foreach (var row in rows) // batch-loop: at most one page of cards; in-process catalog lookups only
        {
            if (row.TripId is null) continue;
            var card = Card(row, viewer, paymentOn, now, today);
            card.CoverUrl = Cover(row.PlaceImage);
            if (card.CoverUrl is null && catalogUp && row.CityKey is { } key)
            {
                var (available, city) = await catalog.FindAsync(key);
                catalogUp = available;
                card.CoverUrl = OwnPhoto(city?.CoverUrl);
            }
            cards.Add(card);
        }
        return cards;
    }

    public static string? Cover(string? image) => OwnPhoto(CloudinaryThumb.Apply(image, CloudinaryThumb.SpotCard));

    // Only a plan made on a spot says so; PlaceName of a plan is that spot's name.
    public static OutingSpotDto? SpotOf(string? kind, string? placeRef, string? placeName)
        => kind == OutingKinds.Plan && placeRef is not null && placeName is not null
           && placeRef.StartsWith(OutingFields.SpotRefPrefix, StringComparison.Ordinal)
            ? new OutingSpotDto { SpotId = placeRef[OutingFields.SpotRefPrefix.Length..], Name = placeName }
            : null;

    // A cover is only ever a photo of our own image host (the admin uploads); any other URL is not sent.
    public static string? OwnPhoto(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
           && (uri.Host.Equals("cloudinary.com", StringComparison.OrdinalIgnoreCase)
               || uri.Host.EndsWith(".cloudinary.com", StringComparison.OrdinalIgnoreCase))
            ? url
            : null;

    // Before the instance reports ready: the plans "all" first page, the events first page of the busiest cities, the mixed
    // first pages (soonest and popular, all events and plans only), the newest events page, the events first page of the busiest
    // districts and the destination counts.
    public async Task WarmAsync(int topCities, CancellationToken ct)
    {
        var plans = new FeedQuery(OutingKinds.Plan, null, null, false, null, null, OutingLimits.PageDefault);
        await cache.WarmAsync(OutingFeedKeys.Page(OutingKinds.Plan, OutingFeedKeys.ScopeAll, null, null, OutingLimits.PageDefault),
            _ => LoadPageAsync(FeedPageSpec.Of(plans, []), null, 1, OutingLimits.PageDefault), ct);
        var cities = await db.Database.SqlQueryRaw<long>(TopEventCitiesSql, Int("take", topCities)).ToListAsync(ct);
        foreach (var city in cities) // batch-loop: at most topCities (20) first pages, once at startup
        {
            var events = new FeedQuery(OutingKinds.Event, city, null, false, null, null, OutingLimits.PageDefault);
            await cache.WarmAsync(OutingFeedKeys.Page(OutingKinds.Event, OutingFeedKeys.CityScope(city), null, null, OutingLimits.PageDefault),
                _ => LoadPageAsync(FeedPageSpec.Of(events, []), null, 1, OutingLimits.PageDefault), ct);
        }

        foreach (var spec in WarmMixedSpecs) // batch-loop: four first pages, once at startup
            await cache.WarmAsync(spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault),
                _ => LoadPageAsync(spec, null, 1, OutingLimits.PageDefault), ct);

        await cache.WarmAsync(FeedPageSpec.LatestEvents.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault),
            _ => LoadPageAsync(FeedPageSpec.LatestEvents, null, 1, OutingLimits.PageDefault), ct);

        var districts = await db.Database.SqlQueryRaw<Guid>(TopEventDistrictsSql, Int("take", topCities)).ToListAsync(ct);
        foreach (var district in districts) // batch-loop: at most topCities (20) first pages, once at startup
        {
            var spec = FeedPageSpec.District(district, null);
            await cache.WarmAsync(spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault),
                _ => LoadPageAsync(spec, null, 1, OutingLimits.PageDefault), ct);
        }

        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IDestinationCounts>() is { } destinations) await destinations.TopAsync(ct);
    }

    public static readonly IReadOnlyList<FeedPageSpec> WarmMixedSpecs =
    [
        FeedPageSpec.ByStart(EventScope.All, null, OutingLimits.UpcomingDays),
        FeedPageSpec.ByStart(EventScope.None, null, OutingLimits.UpcomingDays),
        FeedPageSpec.Popular(EventScope.All, null), FeedPageSpec.Popular(EventScope.None, null),
    ];

    private async Task<FeedIdPage> LoadPageAsync(FeedPageSpec spec, FeedCursor? cursor, int depth, int limit)
    {
        var at = cursor?.At ?? FirstAt(spec.Shape, clock.GetUtcNow().UtcDateTime);
        var id = cursor?.Id ?? FirstId(spec.Shape);
        var popular = spec.Shape == FeedShape.AllPopular;
        var afterMembers = popular ? cursor?.Members : null;
        List<NpgsqlParameter> ps =
        [
            At("at", at), Uuid("id", id), Int("take", limit + 1),
            new("who", NpgsqlDbType.Text) { Value = (object?)spec.WhoResidual ?? DBNull.Value },
        ];
        if (spec.CityKey is { } city) ps.Add(new NpgsqlParameter("city", NpgsqlDbType.Bigint) { Value = city });
        if (spec.Keys.Count > 0) ps.Add(new NpgsqlParameter("keys", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = spec.Keys.ToArray() });
        if (afterMembers is { } m) ps.Add(new NpgsqlParameter("m", NpgsqlDbType.Smallint) { Value = (short)m });
        // An around page filters events by city list; every other mixed shape by the viewer's scope.
        if (spec.EventKeys is { } eventKeys)
            ps.Add(new NpgsqlParameter("eventKeys", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = eventKeys.ToArray() });
        else if (spec.Events is { } events)
        {
            ps.Add(new NpgsqlParameter("allEvents", NpgsqlDbType.Boolean) { Value = events.AllEvents });
            ps.Add(new NpgsqlParameter("eventCity", NpgsqlDbType.Bigint) { Value = (object?)events.EventCity ?? DBNull.Value });
        }
        if (spec.DistrictId is { } district) ps.Add(Uuid("district", district));
        if (spec.Days is { } days) ps.Add(At("until", IstTime.IstMidnightUtc(IstTime.TodayIst(clock.GetUtcNow().UtcDateTime).AddDays(days))));
        if (spec.From is { } from && spec.To is { } to)
        {
            ps.Add(new NpgsqlParameter("from", NpgsqlDbType.Date) { Value = from });
            ps.Add(new NpgsqlParameter("to", NpgsqlDbType.Date) { Value = to });
            ps.Add(At("fromAt", IstTime.IstMidnightUtc(from)));
            ps.Add(At("toAt", IstTime.IstMidnightUtc(to.AddDays(1))));
        }
        var sql = spec.Shape switch
        {
            FeedShape.PlansWomen => PlansWomenSql,
            FeedShape.PlansCity => PlansCitySql,
            FeedShape.PlansNear => PlansNearSql,
            FeedShape.EventsCity => EventsCitySql,
            FeedShape.EventsNear => EventsNearSql,
            FeedShape.AllByStart => spec.Days is null ? AllByStartSql : AllByStartWithinSql,
            FeedShape.AllPopular => afterMembers switch { null => AllPopularSql, 0 => AllPopularNewSql, _ => AllPopularAfterSql },
            FeedShape.AllAround => spec.HasDates ? AllKeysDatesSql : AllKeysSql,
            FeedShape.AllCity => spec.HasDates ? AllCityDatesSql : AllCitySql,
            FeedShape.EventsDistrict => EventsDistrictSql,
            FeedShape.EventsNewest => EventsNewestSql,
            _ => PlansAllSql,
        };
        // Shared by every waiting viewer: its own context, never cancelled by the request that happened to start it.
        await using var scope = scopes.CreateAsyncScope();
        var pageDb = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (popular)
        {
            var ranked = await pageDb.Database.SqlQueryRaw<PopularRow>(sql, ps.ToArray()).ToListAsync(CancellationToken.None);
            metrics.PageQuery();
            var top = ranked.Take(limit).ToList();
            var after = ranked.Count > limit && top.Count > 0
                ? KeysetCursor.SignList(OutingFeedKeys.PopularList(spec.WhoResidual), top[^1].Members,
                    DateTime.SpecifyKind(top[^1].SortAt, DateTimeKind.Utc).Ticks, top[^1].Id, depth + 1)
                : null;
            return new FeedIdPage(top.Select(r => r.Id).ToList(), after);
        }
        var rows = await pageDb.Database.SqlQueryRaw<IdRow>(sql, ps.ToArray()).ToListAsync(CancellationToken.None);
        metrics.PageQuery();
        var take = rows.Take(limit).ToList();
        var next = rows.Count > limit && take.Count > 0 ? KeysetCursor.Sign(take[^1].SortAt, take[^1].Id, depth + 1) : null;
        return new FeedIdPage(take.Select(r => r.Id).ToList(), next);
    }

    // Newest-first shapes start above every row; soonest-first shapes below every row, AllByStart at 00:00 IST today.
    public static DateTime FirstAt(FeedShape shape, DateTime nowUtc) => shape switch
    {
        FeedShape.PlansAll or FeedShape.PlansWomen or FeedShape.PlansCity or FeedShape.PlansNear or FeedShape.EventsNewest => NewestAt,
        FeedShape.AllByStart => IstTime.IstMidnightUtc(IstTime.TodayIst(nowUtc)),
        _ => OldestAt,
    };

    public static Guid FirstId(FeedShape shape)
        => shape is FeedShape.PlansAll or FeedShape.PlansWomen or FeedShape.PlansCity or FeedShape.PlansNear or FeedShape.EventsNewest
            ? NewestId
            : Guid.Empty;

    // Catalog cities within the near radius of the centre city (the nearest NearKeysMax, the centre included). Null = catalog down.
    private async Task<IReadOnlyList<long>?> NearKeysAsync(long center, string kind, CancellationToken ct)
    {
        var snapshot = await catalog.GetAsync(ct);
        if (snapshot is null) return null;
        var origin = snapshot.Cities.FirstOrDefault(c => c.CityKey == center);
        if (origin is null) return [center];
        var radius = kind == OutingKinds.Event ? OutingLimits.EventsNearKm : OutingLimits.PlansNearKm;
        return NearCityKeys(origin, snapshot.Cities, radius, NearKeysMax);
    }

    public static IReadOnlyList<long> NearCityKeys(TripCityInfo origin, IEnumerable<TripCityInfo> cities, double radiusKm, int max)
        => cities
            .Select(c => (c.CityKey, Km: c.CityKey == origin.CityKey ? 0 : DistanceKm(origin.Latitude, origin.Longitude, c.Latitude, c.Longitude)))
            .Where(x => x.Km <= radiusKm)
            .OrderBy(x => x.Km).ThenBy(x => x.CityKey)
            .Take(max)
            .Select(x => x.CityKey)
            .OrderBy(k => k)
            .ToList();

    // "Near <City>" (straight line, never shown): the nearest NearKeysMax OTHER cities within PlansNearKm, and the ones within
    // EventsNearKm. A city that is not in the catalog has nothing around it.
    public static (IReadOnlyList<long> Plans, IReadOnlyList<long> Events) AroundKeys(long center, IReadOnlyList<TripCityInfo> cities)
    {
        var origin = cities.FirstOrDefault(c => c.CityKey == center);
        if (origin is null) return ([], []);
        IReadOnlyList<long> Within(double km)
            => NearCityKeys(origin, cities, km, NearKeysMax + 1).Where(k => k != center).Take(NearKeysMax).ToList();
        return (Within(OutingLimits.PlansNearKm), Within(OutingLimits.EventsNearKm));
    }

    public static double DistanceKm(double lat1, double lng1, double lat2, double lng2)
    {
        const double r = 6371.0088;
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLng = (lng2 - lng1) * Math.PI / 180;
        var a = Math.Pow(Math.Sin(dLat / 2), 2)
                + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Pow(Math.Sin(dLng / 2), 2);
        return 2 * r * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    // A feed card (LivePublic, so never read-only or locked, visibility public). The viewer's own one has the owner shape.
    public static OutingCardDto Card(OverlayRow r, OverlayRow viewer, bool paymentOn, DateTime nowUtc, DateOnly todayIst)
    {
        var seats = r.Seats ?? 0;
        var members = r.MemberCount ?? 0;
        return new OutingCardDto
        {
            TripId = r.TripId!.Value,
            Kind = OutingKinds.ToWire(r.Kind!),
            Title = r.Title ?? string.Empty,
            City = new CityRefDto { Key = r.CityKey ?? 0, Name = r.CityName ?? string.Empty, State = r.StateName },
            When = When(r),
            PlaceName = r.Kind == OutingKinds.Event ? r.PlaceName : null,
            Seats = seats,
            SeatsLeft = Math.Max(0, seats - members),
            GoingCount = members + 1,
            JoinGender = r.JoinGender ?? JoinGenders.Anyone,
            Visibility = OutingVisibilities.WirePublic,
            Owner = Owner(r, paymentOn, nowUtc, todayIst),
            MyState = r.IsOwner == true ? OutingMyStates.Owner : MyState(r, viewer, nowUtc),
            Status = OutingWireStatuses.Of(r.State ?? OutingStates.Active, r.Kind!, r.DateMode, r.StartDate, r.EndDate, todayIst),
            ReadOnly = r.IsOwner == true ? null : false,
            Locked = r.IsOwner == true ? false : null,
            Spot = SpotOf(r.Kind, r.PlaceRef, r.PlaceName),
            CreatedAt = DateTime.SpecifyKind(r.CreatedAt ?? default, DateTimeKind.Utc),
        };
    }

    public static OutingWhenDto When(OverlayRow r)
    {
        if (r.Kind == OutingKinds.Event)
            return new OutingWhenDto { Mode = OutingDateModes.WireAt, EventAt = r.EventAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null };
        if (r.DateMode == OutingDateModes.Rough)
            return new OutingWhenDto { Mode = OutingDateModes.WireRough, Months = r.WindowMonths, WindowUntil = r.WindowUntil };
        return new OutingWhenDto { Mode = OutingDateModes.WireExact, StartDate = r.StartDate, EndDate = r.EndDate };
    }

    // Member > invited > requested > not open (gender, full, requests full, asked again too soon, removed) > none.
    public static string MyState(OverlayRow r, OverlayRow viewer, DateTime nowUtc)
    {
        if (r.MyMember == TripMemberStatuses.Joined) return OutingMyStates.Member;
        if (r.MyInviteLive == true) return OutingMyStates.Invited;
        if (r.MyRequest == JoinRequestStatuses.Waiting) return OutingMyStates.Requested;
        var notOpen = !OutingGenderRule.CanJoin(r.JoinGender ?? JoinGenders.Anyone, viewer.ViewerGender, viewer.ViewerReviewAt is not null)
                      || (r.MemberCount ?? 0) >= (r.Seats ?? 0)
                      || r.RequestsFull == true
                      || r.MyMember == TripMemberStatuses.Removed
                      || (r.MyRequest == JoinRequestStatuses.Declined && r.MyRequestDecidedAt is { } decided
                          && DateTime.SpecifyKind(decided, DateTimeKind.Utc) > nowUtc - SocialLimits.AskAgainAfter);
        return notOpen ? OutingMyStates.NotOpen : OutingMyStates.None;
    }

    private static PersonLiteDto Owner(OverlayRow r, bool paymentOn, DateTime nowUtc, DateOnly todayIst) => new()
    {
        UserId = r.OwnerId!.Value,
        Name = r.OwnerName ?? string.Empty,
        PhotoUrl = CloudinaryThumb.Apply(r.OwnerPhoto, CloudinaryThumb.PersonFace),
        Initial = Initial(r.OwnerName),
        Age = r.OwnerBirthYear is > 0 && r.OwnerBirthMonth is > 0 ? OutingClock.Age(r.OwnerBirthYear.Value, r.OwnerBirthMonth.Value, todayIst) : null,
        HomeCity = r.OwnerHomeCity,
        Level = TravelLevels.Level(r.OwnerTrips ?? 0),
        Plus = ActiveLines.Badge(paymentOn, r.OwnerPlus == true),
        ActiveLine = ActiveLines.Of(r.OwnerLastActive, todayIst),
    };

    private static string Initial(string? name)
    {
        var t = name?.Trim();
        return string.IsNullOrEmpty(t) ? "?" : char.ToUpperInvariant(t[0]).ToString();
    }

    private static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };

    private static NpgsqlParameter Int(string name, int value) => new(name, NpgsqlDbType.Integer) { Value = value };

    private static NpgsqlParameter At(string name, DateTime value)
        => new(name, NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(value, DateTimeKind.Utc) };

    private sealed class IdRow
    {
        public Guid Id { get; set; }
        public DateTime SortAt { get; set; }
    }

    private sealed class PopularRow
    {
        public Guid Id { get; set; }
        public DateTime SortAt { get; set; }
        public short Members { get; set; }
    }

    public sealed class OverlayRow
    {
        public Guid? ViewerId { get; set; }
        public string? ViewerGender { get; set; }
        public DateTime? ViewerReviewAt { get; set; }
        public long? ViewerEventCityKey { get; set; }
        public long? Ord { get; set; }
        public Guid? TripId { get; set; }
        public string? Kind { get; set; }
        public string? Title { get; set; }
        public long? CityKey { get; set; }
        public string? CityName { get; set; }
        public string? StateName { get; set; }
        public string? DateMode { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
        public short? WindowMonths { get; set; }
        public DateOnly? WindowUntil { get; set; }
        public DateTime? EventAt { get; set; }
        public string? PlaceName { get; set; }
        public short? Seats { get; set; }
        public short? MemberCount { get; set; }
        public string? JoinGender { get; set; }
        public string? State { get; set; }
        public DateTime? CreatedAt { get; set; }
        public Guid? OwnerId { get; set; }
        public string? OwnerName { get; set; }
        public string? OwnerPhoto { get; set; }
        public int? OwnerTrips { get; set; }
        public string? OwnerHomeCity { get; set; }
        public short? OwnerBirthYear { get; set; }
        public short? OwnerBirthMonth { get; set; }
        public DateOnly? OwnerLastActive { get; set; }
        public bool? OwnerPlus { get; set; }
        public string? MyMember { get; set; }
        public bool? MyInviteLive { get; set; }
        public string? MyRequest { get; set; }
        public DateTime? MyRequestDecidedAt { get; set; }
        public bool? RequestsFull { get; set; }
        public string? PlaceImage { get; set; }
        public string? PlaceRef { get; set; }
        public bool? IsOwner { get; set; }
    }
}

// A read cursor: the keyset position and the page number it opens. Members = the member count of that row, only for the
// most-members list.
public sealed record FeedCursor(DateTime At, Guid Id, int Depth, int? Members = null);

// kind = OutingKinds code or FeedKinds.WireAll (mixed); who = JoinGenders code or null; cityKey required for events (unless
// districtId) and for near. sort = FeedSorts value (null = the default of the kind); from / to = IST days, only with all + cityKey;
// Around = "Near <City>", only with all + cityKey.
public sealed record FeedQuery(
    string Kind, long? CityKey, string? Who, bool Near, FeedCursor? Cursor, string? CursorText, int Limit,
    string? Sort = null, DateOnly? From = null, DateOnly? To = null, Guid? DistrictId = null, bool Around = false, int? Days = null);

public enum FeedShape
{
    PlansAll,
    PlansWomen,
    PlansCity,
    PlansNear,
    EventsCity,
    EventsNear,
    AllByStart,
    AllPopular,
    AllCity,
    EventsDistrict,
    AllAround,
    EventsNewest,
}

// Which statement serves the page and the cache scope it is stored under ("all", "c{cityKey}", "n{cityKey}", "r{cityKey}",
// "d{districtId}", "latest"). EventKeys = the cities whose events an around page carries.
// Events = the event scope of a mixed shape; From / To = the dates of a city search (such a page is never stored).
public sealed record FeedPageSpec(
    FeedShape Shape, string Scope, long? CityKey, IReadOnlyList<long> Keys, string? WhoResidual,
    EventScope? Events = null, Guid? DistrictId = null, DateOnly? From = null, DateOnly? To = null,
    IReadOnlyList<long>? EventKeys = null, int? Days = null)
{
    public bool HasDates => From is not null && To is not null;

    public static FeedPageSpec ByStart(EventScope events, string? who, int? days = null)
        => new(FeedShape.AllByStart, OutingFeedKeys.ScopeAll, null, [], who, events, Days: days);

    public static FeedPageSpec Popular(EventScope events, string? who)
        => new(FeedShape.AllPopular, OutingFeedKeys.ScopeAll, null, [], who, events);

    public static FeedPageSpec District(Guid districtId, string? who)
        => new(FeedShape.EventsDistrict, OutingFeedKeys.DistrictScope(districtId), null, [], who, null, districtId);

    // The newest events from anywhere: one page, the same for every viewer.
    public static readonly FeedPageSpec LatestEvents = new(FeedShape.EventsNewest, OutingFeedKeys.ScopeLatest, null, [], null);

    // "Near <City>": the viewer's event scope cut down to the cities inside the events radius. The scope in the key is the
    // EFFECTIVE one (none when his event city is not near), so equal pages share one key.
    public static FeedPageSpec Around(FeedQuery q, EventScope viewer, IReadOnlyList<long> planKeys, IReadOnlyList<long> nearEventKeys)
    {
        IReadOnlyList<long> events = [];
        var effective = EventScope.None;
        if (viewer.AllEvents)
        {
            events = nearEventKeys;
            effective = EventScope.All;
        }
        else if (viewer.EventCity is { } own && nearEventKeys.Contains(own))
        {
            events = [own];
            effective = EventScope.City(own);
        }
        return new FeedPageSpec(FeedShape.AllAround, OutingFeedKeys.AroundScope(q.CityKey!.Value), null, planKeys, q.Who, effective, null,
            q.From, q.To, events);
    }

    // kind=all: a city list (events only when it is the viewer's event city or Travel mode), else popular or soonest.
    public static FeedPageSpec Mixed(FeedQuery q, EventScope viewer)
    {
        if (q.CityKey is { } city)
            return new FeedPageSpec(FeedShape.AllCity, OutingFeedKeys.CityScope(city), city, [], q.Who, viewer.ForCity(city), null, q.From, q.To);
        return q.Sort == FeedSorts.Popular ? Popular(viewer, q.Who) : ByStart(viewer, q.Who, q.Days);
    }

    // The page key. A dated key only names the per-process single flight: such a page is never written to the store.
    public string Key(string kind, string? who, string? cursor, int limit) => Shape switch
    {
        FeedShape.AllByStart => OutingFeedKeys.Mixed(FeedSorts.Start, Scope, Events!.KeyPart, who, cursor, limit) + DaysPart,
        FeedShape.AllPopular => OutingFeedKeys.Mixed(FeedSorts.Popular, Scope, Events!.KeyPart, who, cursor, limit),
        FeedShape.AllCity or FeedShape.AllAround => OutingFeedKeys.Mixed(FeedSorts.Start, Scope, Events!.KeyPart, who, cursor, limit) + DatesPart,
        FeedShape.EventsDistrict or FeedShape.EventsNewest => OutingFeedKeys.Page(OutingKinds.Event, Scope, who, cursor, limit),
        _ => OutingFeedKeys.Page(kind, Scope, who, cursor, limit),
    };

    private string DaysPart => Days is { } days ? ":d" + days.ToString(CultureInfo.InvariantCulture) : string.Empty;

    private string DatesPart => HasDates
        ? ":f" + From!.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ":t" + To!.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
        : string.Empty;

    public static FeedPageSpec Of(FeedQuery q, IReadOnlyList<long> nearKeys)
    {
        if (q.Kind == OutingKinds.Event)
            return q.Near
                ? new FeedPageSpec(FeedShape.EventsNear, OutingFeedKeys.NearScope(q.CityKey!.Value), null, nearKeys, q.Who)
                : new FeedPageSpec(FeedShape.EventsCity, OutingFeedKeys.CityScope(q.CityKey!.Value), q.CityKey, [], q.Who);
        if (q.Near) return new FeedPageSpec(FeedShape.PlansNear, OutingFeedKeys.NearScope(q.CityKey!.Value), null, nearKeys, q.Who);
        if (q.CityKey is { } city) return new FeedPageSpec(FeedShape.PlansCity, OutingFeedKeys.CityScope(city), city, [], q.Who);
        return q.Who == JoinGenders.Women
            ? new FeedPageSpec(FeedShape.PlansWomen, OutingFeedKeys.ScopeAll, null, [], null)
            : new FeedPageSpec(FeedShape.PlansAll, OutingFeedKeys.ScopeAll, null, [], q.Who);
    }
}

public sealed record FeedOutcome(PageDto<OutingCardDto>? Page, string? ErrorType, object? ErrorData)
{
    public bool Ok => Page is not null;

    public static FeedOutcome Success(PageDto<OutingCardDto> page) => new(page, null, null);

    public static FeedOutcome Fail(string type, object? data = null) => new(null, type, data);

    public static FeedOutcome Plus(string feature, SeekerLimits limits)
        => Fail(SocialErrorTypes.PlusRequired, new { feature, canUpgrade = limits.CanUpgrade, planState = limits.PlanState });
}
