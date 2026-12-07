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

    // Events near a city, soonest first (ix_trips_feed_city_events).
    private static readonly string EventsNearSql = $"""
        SELECT x."Id", x."SortAt" FROM unnest(@keys) AS k(key)
        CROSS JOIN LATERAL (
          SELECT t."Id", t."EventAt" AS "SortAt" FROM "Trips" t
          WHERE t."Kind" = '{OutingKinds.Event}' AND t."CityKey" = k.key AND t."DistrictId" = @district AND {FeedRow}
            AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."EventAt", t."Id") > (@at, @id)
          ORDER BY t."EventAt", t."Id" LIMIT @take) x
        ORDER BY x."SortAt", x."Id" LIMIT @take
        """;

    private static readonly string EventsNewestSql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Event}' AND {FeedRow}
          AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    private static readonly string EventsNewestDistrictSql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Event}' AND t."DistrictId" = @district AND t."DistrictId" IS NOT NULL AND {FeedRow}
          AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    // Bike rides from anywhere, soonest start first (ix_trips_feed_rides).
    private static readonly string RidesAllSql = $"""
        SELECT t."Id", t."EventAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Ride}' AND {FeedRow}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."EventAt", t."Id") > (@at, @id)
        ORDER BY t."EventAt", t."Id" LIMIT @take
        """;

    // Bike rides to one destination city, soonest first (ix_trips_feed_city_at: FeedAt = EventAt of a ride).
    private static readonly string RidesCitySql = $"""
        SELECT t."Id", t."FeedAt" AS "SortAt" FROM "Trips" t
        WHERE t."CityKey" = @city AND t."Kind" = '{OutingKinds.Ride}' AND {FeedRow}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."FeedAt", t."Id") > (@at, @id)
        ORDER BY t."FeedAt", t."Id" LIMIT @take
        """;

    // "Ride Squads Near You": rides that meet in one district, soonest first (ix_trips_feed_district_rides).
    private static readonly string RidesDistrictSql = $"""
        SELECT t."Id", t."EventAt" AS "SortAt" FROM "Trips" t
        WHERE t."Kind" = '{OutingKinds.Ride}' AND t."DistrictId" = @district AND t."DistrictId" IS NOT NULL AND {FeedRow}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."EventAt", t."Id") > (@at, @id)
        ORDER BY t."EventAt", t."Id" LIMIT @take
        """;

    // Join a Trip "All": plans and rides from anywhere and the public events of ONE district (@eventDistrict, null = none), newest
    // created first. Two bounded index ranges (ix_trips_feed_new_outings, ix_trips_feed_district_new_events) merged on (CreatedAt, Id).
    private static readonly string AllNewestSql = $"""
        SELECT x."Id", x."SortAt" FROM (
          (SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
            WHERE t."Kind" <> '{OutingKinds.Event}' AND {FeedRow}
              AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."CreatedAt", t."Id") < (@at, @id)
            ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take)
          UNION ALL
          (SELECT t."Id", t."CreatedAt" AS "SortAt" FROM "Trips" t
            WHERE t."Kind" = '{OutingKinds.Event}' AND t."DistrictId" = @eventDistrict AND {FeedRow}
              AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."CreatedAt", t."Id") < (@at, @id)
            ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take)) x
        ORDER BY x."SortAt" DESC, x."Id" DESC LIMIT @take
        """;

    // ---------------------------------------------------------------- mixed pages (plans, rides and events by FeedAt)

    // Plans and rides for everybody; public events of the viewer's event scope (none, one district, all).
    private const string EventScopeSql = "(t.\"Kind\" <> 'E' OR @allEvents OR t.\"DistrictId\" = @eventDistrict)";

    // Trending and its see-all list: plans only (ix_trips_feed_popular, ix_trips_feed_new).
    private static readonly string TrendingKind = $"t.\"Kind\" = '{OutingKinds.Plan}'";

    // Upcoming and its see-all list: plans and rides (ix_trips_feed_at, the same literal as its filter). Events: Latest Events.
    private static readonly string UpcomingKind = $"t.\"Kind\" <> '{OutingKinds.Event}'";

    // Soonest first from the start of the IST day (@at, @id = that instant and the empty id on the first page; ix_trips_feed_at).
    private static readonly string AllByStartSql = $"""
        SELECT t."Id", t."FeedAt" AS "SortAt" FROM "Trips" t
        WHERE {FeedRow} AND {UpcomingKind}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."FeedAt", t."Id") > (@at, @id)
        ORDER BY t."FeedAt", t."Id" LIMIT @take
        """;

    // AllByStart cut at 00:00 IST of today + days; open-date (rough window) plans have no start day and are left out.
    private static readonly string AllByStartWithinSql = $"""
        SELECT t."Id", t."FeedAt" AS "SortAt" FROM "Trips" t
        WHERE {FeedRow} AND {UpcomingKind}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."FeedAt", t."Id") > (@at, @id)
          AND t."FeedAt" < @until AND t."DateMode" IS DISTINCT FROM '{OutingDateModes.Rough}'
        ORDER BY t."FeedAt", t."Id" LIMIT @take
        """;

    // The most-members list has two parts. Joined: most members, then soonest (ix_trips_feed_popular, the literal > 0 proves
    // its predicate). New: nobody joined yet, newest created first (ix_trips_feed_new); its rows report 0 members and their
    // creation time, so a cursor with 0 members is a position in the second part.
    private static readonly string PopularJoinedBranch = $"""
        (SELECT t."Id", t."FeedAt" AS "SortAt", t."MemberCount" AS "Members" FROM "Trips" t
          WHERE t."MemberCount" > 0 AND {FeedRow} AND {TrendingKind}
            AND (@who::text IS NULL OR t."JoinGender" = @who)
          ORDER BY t."MemberCount" DESC, t."FeedAt", t."Id" LIMIT @take)
        """;

    private static readonly string PopularNewBranch = $"""
        (SELECT t."Id", t."CreatedAt" AS "SortAt", 0::smallint AS "Members" FROM "Trips" t
          WHERE t."MemberCount" = 0 AND {FeedRow} AND {TrendingKind}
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
             AND {FeedRow} AND {TrendingKind} AND (@who::text IS NULL OR t."JoinGender" = @who)
           ORDER BY t."MemberCount" DESC, t."FeedAt", t."Id" LIMIT @take)
          UNION ALL
          (SELECT t."Id", t."FeedAt" AS "SortAt", t."MemberCount" AS "Members" FROM "Trips" t
           WHERE t."MemberCount" > 0 AND t."MemberCount" < @m
             AND {FeedRow} AND {TrendingKind} AND (@who::text IS NULL OR t."JoinGender" = @who)
           ORDER BY t."MemberCount" DESC, t."FeedAt", t."Id" LIMIT @take)
          UNION ALL
          {PopularNewBranch}) x
        {PopularOrder}
        """;

    // The pages inside the new part (the cursor has 0 members).
    private static readonly string AllPopularNewSql = $"""
        SELECT t."Id", t."CreatedAt" AS "SortAt", 0::smallint AS "Members" FROM "Trips" t
        WHERE t."MemberCount" = 0 AND {FeedRow} AND {TrendingKind}
          AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."CreatedAt", t."Id") < (@at, @id)
        ORDER BY t."CreatedAt" DESC, t."Id" DESC LIMIT @take
        """;

    private static readonly string AllKeysSql = $"""
        SELECT x."Id", x."SortAt" FROM unnest(@keys) AS k(key)
        CROSS JOIN LATERAL (
          SELECT t."Id", t."FeedAt" AS "SortAt" FROM "Trips" t
          WHERE t."CityKey" = k.key AND {FeedRow}
            AND (t."Kind" <> '{OutingKinds.Event}' OR (k.key = ANY(@eventKeys) AND (@allEvents OR t."DistrictId" = @eventDistrict)))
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
            AND (t."Kind" <> '{OutingKinds.Event}' OR (k.key = ANY(@eventKeys) AND (@allEvents OR t."DistrictId" = @eventDistrict)))
            AND (@who::text IS NULL OR t."JoinGender" = @who) AND (t."FeedAt", t."Id") > (@at, @id)
            AND ((t."Kind" = '{OutingKinds.Plan}' AND t."DateMode" = '{OutingDateModes.Exact}' AND t."StartDate" <= @to AND t."EndDate" >= @from)
              OR (t."Kind" = '{OutingKinds.Plan}' AND t."DateMode" = '{OutingDateModes.Rough}' AND t."WindowUntil" >= @from)
              OR (t."Kind" = '{OutingKinds.Event}' AND t."FeedAt" >= @fromAt AND t."FeedAt" < @toAt)
              OR (t."Kind" = '{OutingKinds.Ride}' AND t."FeedAt" >= @fromAt AND t."FeedAt" < @toAt))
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
            OR (t."Kind" = '{OutingKinds.Event}' AND t."FeedAt" >= @fromAt AND t."FeedAt" < @toAt)
            OR (t."Kind" = '{OutingKinds.Ride}' AND t."FeedAt" >= @fromAt AND t."FeedAt" < @toAt))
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

    // ---------------------------------------------------------------- the viewer's own rows of a list (never cached)

    private const string Who = "(@who::text IS NULL OR t.\"JoinGender\" = @who)";

    private static readonly string IsPlan = $"t.\"Kind\" = '{OutingKinds.Plan}'";
    private static readonly string IsEvent = $"t.\"Kind\" = '{OutingKinds.Event}'";
    private static readonly string IsRide = $"t.\"Kind\" = '{OutingKinds.Ride}'";
    private static readonly string NotEvent = $"t.\"Kind\" <> '{OutingKinds.Event}'";

    // PUBLIC events that the public page of a scoped list leaves out (the complement of EventScopeSql). The viewer's own are
    // added to every scoped list; a friend's to Home and its see-all only.
    private static readonly string OwnOutsideScope =
        $"{IsEvent} AND NOT @allEvents AND NOT COALESCE(t.\"DistrictId\" = @eventDistrict, false)";

    private static readonly string DateRange = $"""
        ((t."Kind" = '{OutingKinds.Plan}' AND t."DateMode" = '{OutingDateModes.Exact}' AND t."StartDate" <= @to AND t."EndDate" >= @from)
          OR (t."Kind" = '{OutingKinds.Plan}' AND t."DateMode" = '{OutingDateModes.Rough}' AND t."WindowUntil" >= @from)
          OR (t."Kind" = '{OutingKinds.Event}' AND t."FeedAt" >= @fromAt AND t."FeedAt" < @toAt)
          OR (t."Kind" = '{OutingKinds.Ride}' AND t."FeedAt" >= @fromAt AND t."FeedAt" < @toAt))
        """;

    private static readonly string AroundArea = $"t.\"CityKey\" = ANY(@keys) AND ({NotEvent} OR t.\"CityKey\" = ANY(@eventKeys))";

    // The candidates with the same owner and block rule as the overlay, so a row the overlay would drop never takes a slot.
    private static string MineFrom(string filter, string? ownPublic, string? friendPublic = null) => $"""
        FROM {OutingSql.PersonalCandidates("@me", filter, ownPublic, friendPublic)} c
        JOIN "Users" o ON o."Id" = c."OwnerUserId" AND o."IsActive" AND o."RoleId" = {TravellerOnly.SeekerRoleSql}
        WHERE ({OutingSql.IsOwner("c", "@me")} OR ({OutingSql.NotBlocked("c", "@me")} AND {OutingSql.NoBlockWithMembers("c", "@me")}))
        """;

    private static string MineNewest(string filter, string? ownPublic = null, string? friendPublic = null) => $"""
        SELECT c."Id", c."CreatedAt" AS "SortAt", 0::smallint AS "Members"
        {MineFrom(filter, ownPublic, friendPublic)} AND (c."CreatedAt", c."Id") < (@at, @id)
        ORDER BY c."CreatedAt" DESC, c."Id" DESC LIMIT @take
        """;

    private static string MineSoonest(string filter, string? ownPublic = null, string? friendPublic = null) => $"""
        SELECT c."Id", c."FeedAt" AS "SortAt", 0::smallint AS "Members"
        {MineFrom(filter, ownPublic, friendPublic)} AND (c."FeedAt", c."Id") > (@at, @id)
        ORDER BY c."FeedAt", c."Id" LIMIT @take
        """;

    private static readonly string MinePlansAll = MineNewest($"{IsPlan} AND {Who}");
    private static readonly string MinePlansWomen = MineNewest($"{IsPlan} AND t.\"JoinGender\" = '{JoinGenders.Women}'");
    private static readonly string MinePlansCity = MineNewest($"{IsPlan} AND t.\"CityKey\" = @city AND {Who}");
    private static readonly string MinePlansNear = MineNewest($"{IsPlan} AND t.\"CityKey\" = ANY(@keys) AND {Who}");
    private static readonly string MineEventsNear = MineSoonest(
        $"{IsEvent} AND t.\"CityKey\" = ANY(@keys) AND t.\"DistrictId\" = @district AND {Who}");
    private static readonly string MineEventsDistrict = MineSoonest($"{IsEvent} AND t.\"DistrictId\" = @district AND {Who}");
    private static readonly string MineEventsNewest = MineNewest(IsEvent, OwnOutsideScope, OwnOutsideScope);
    private static readonly string MineByStart = MineSoonest($"{NotEvent} AND {Who}");
    private static readonly string MineByStartWithin = MineSoonest(
        $"{NotEvent} AND {Who} AND t.\"FeedAt\" < @until AND t.\"DateMode\" IS DISTINCT FROM '{OutingDateModes.Rough}'");
    private static readonly string MineCity = MineSoonest($"t.\"CityKey\" = @city AND {Who}", OwnOutsideScope);
    private static readonly string MineCityDates = MineSoonest($"t.\"CityKey\" = @city AND {Who} AND {DateRange}", OwnOutsideScope);
    private static readonly string MineAround = MineSoonest($"{AroundArea} AND {Who}", OwnOutsideScope);
    private static readonly string MineAroundDates = MineSoonest($"{AroundArea} AND {Who} AND {DateRange}", OwnOutsideScope);
    private static readonly string MineRidesAll = MineSoonest($"{IsRide} AND {Who}");
    private static readonly string MineRidesCity = MineSoonest($"{IsRide} AND t.\"CityKey\" = @city AND {Who}");
    private static readonly string MineRidesDistrict = MineSoonest($"{IsRide} AND t.\"DistrictId\" = @district AND {Who}");
    // The union of the personal rows of the three single-kind lists of the screen (plans, rides, events of the district).
    private static readonly string MineAllNewest = MineNewest($"({NotEvent} OR t.\"DistrictId\" = @eventDistrict) AND {Who}");

    // The same two parts and order as the public most-members list. @m null = the first page.
    private static readonly string MinePopular = $"""
        SELECT x."Id", x."SortAt", x."Members" FROM (
          SELECT c."Id", CASE WHEN c."MemberCount" > 0 THEN c."FeedAt" ELSE c."CreatedAt" END AS "SortAt", c."MemberCount" AS "Members"
          {MineFrom($"{IsPlan} AND {Who}", null)}) x
        WHERE @m::smallint IS NULL
           OR (@m::smallint > 0 AND ((x."Members" = @m::smallint AND (x."SortAt", x."Id") > (@at, @id)) OR x."Members" < @m::smallint))
           OR (@m::smallint = 0 AND x."Members" = 0 AND (x."SortAt", x."Id") < (@at, @id))
        {PopularOrder}
        """;

    public static string PersonalSql(FeedPageSpec spec) => spec.Shape switch
    {
        FeedShape.PlansAll => MinePlansAll,
        FeedShape.PlansWomen => MinePlansWomen,
        FeedShape.PlansCity => MinePlansCity,
        FeedShape.PlansNear => MinePlansNear,
        FeedShape.EventsNear => MineEventsNear,
        FeedShape.EventsDistrict => MineEventsDistrict,
        FeedShape.EventsNewest => MineEventsNewest,
        FeedShape.AllByStart => spec.Days is null ? MineByStart : MineByStartWithin,
        FeedShape.AllPopular => MinePopular,
        FeedShape.AllCity => spec.HasDates ? MineCityDates : MineCity,
        FeedShape.AllAround => spec.HasDates ? MineAroundDates : MineAround,
        FeedShape.RidesAll => MineRidesAll,
        FeedShape.RidesCity => MineRidesCity,
        FeedShape.RidesDistrict => MineRidesDistrict,
        FeedShape.AllNewest => MineAllNewest,
        _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Shape, "No personal rows for this shape."),
    };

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
                 t."StartDate", t."EndDate", t."WindowMonths", t."WindowUntil", t."EventAt", t."PlaceName", t."MeetName", t."Seats", t."MemberCount",
                 t."JoinGender", t."State", t."CreatedAt", t."Visibility",
                 (SELECT p."ImageUrl" FROM "TripPlaces" p WHERE p."TripId" = t."Id"
                     AND t."PlaceRef" = '{OutingFields.SpotRefPrefix}' || p."SpotId" LIMIT 1) AS "PlaceImage",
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
          WHERE {OutingSql.ListVisible("t", "@me")}
            AND ({OutingSql.IsOwner("t", "@me")}
              OR ({OutingSql.NotBlocked("t", "@me")} AND {OutingSql.NoBlockWithMembers("t", "@me")}))
        ) c ON TRUE
        ORDER BY c."Ord"
        """;

    public async Task<FeedOutcome> FeedAsync(Guid me, FeedQuery query, CancellationToken ct = default)
    {
        if (query.Kind == FeedKinds.WireAll || query.DistrictId is not null) return await NewShapeAsync(me, query, ct);

        var started = clock.GetTimestamp();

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
        DistrictRefDto? district = null;
        FeedPageSpec spec;
        if (query.Kind == OutingKinds.Event)
        {
            var (refused, area) = await EventAreaAsync(me, query.CityKey!.Value, ct);
            if (refused is not null) return refused;
            district = area;
            // A city (or the viewer's own point) outside every district has no events.
            if (area is null) return FeedOutcome.Success(new PageDto<OutingCardDto>());
            spec = query.Near ? FeedPageSpec.EventsNear(query, nearKeys, area.Id) : FeedPageSpec.District(area.Id, query.Who);
        }
        else if (query.Kind == OutingKinds.Ride)
        {
            spec = FeedPageSpec.Rides(query);
        }
        else
        {
            spec = FeedPageSpec.Of(query, nearKeys);
        }

        var (items, page) = await PageCardsAsync(me, spec, query.Kind, query.Who, query.Cursor, query.CursorText, query.Position, query.Limit, ct);
        metrics.FeedServed(clock.GetElapsedTime(started), items.Count, page.Ids.Count);
        return FeedOutcome.Success(new PageDto<OutingCardDto> { Items = items, NextCursor = page.NextCursor }, district);
    }

    private async Task<(FeedOutcome? Refused, DistrictRefDto? District)> EventAreaAsync(Guid me, long cityKey, CancellationToken ct)
    {
        var head = await facts.HeadAsync(me, ct);
        if (head?.Profile?.EventCityKey is not { } home) return (FeedOutcome.Fail(SocialErrorTypes.LocationRequired), null);
        if (home == cityKey) return (null, (await ownDistrict.OfViewerAsync(head?.Profile?.OwnDistrictId, ct)).District);

        var target = await ownDistrict.OfCityAsync(cityKey, ct);
        if (target.State == DistrictLookup.UnknownCity)
            return (FeedOutcome.Fail(SocialErrorTypes.InvalidPlan, new { field = "cityKey" }), null);
        if (target.State == DistrictLookup.CatalogUnavailable) return (FeedOutcome.Fail(SocialErrorTypes.CityCatalogUnavailable), null);
        if (!(target.Found && target.District!.Id == head.Profile.OwnDistrictId))
        {
            var limits = seekerLimits.ComputeFrom(head);
            if (!limits.TravelMode) return (FeedOutcome.Plus(PlusFeatures.TravelMode, limits), null);
        }
        return (null, target.District);
    }

    private async Task<FeedOutcome> NewShapeAsync(Guid me, FeedQuery query, CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        DistrictRefDto? district = null;
        FeedPageSpec spec;
        if (query.DistrictId is { } districtId)
        {
            if (await DistrictGateAsync(me, districtId, ct) is { } refused) return refused;
            district = await ownDistrict.FindActiveAsync(districtId, ct);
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
        else if (query.Sort == FeedSorts.New)
        {
            // The events of the kind=event rule of cityKey (own district, or another with Travel mode); no city = no events.
            DistrictRefDto? area = null;
            if (query.CityKey is { } city)
            {
                var (refused, found) = await EventAreaAsync(me, city, ct);
                // No stored event city yet: plans and rides still list, without events.
                if (refused is not null && refused.ErrorType != SocialErrorTypes.LocationRequired) return refused;
                area = found;
            }
            district = area;
            spec = FeedPageSpec.Newest(query.Who, area is null ? EventScope.None : EventScope.InDistrict(area.Id));
        }
        else
        {
            // The rails' see-all lists (no city) hold no events: no event scope to read.
            spec = FeedPageSpec.Mixed(query, query.CityKey is null ? EventScope.None : await ViewerEventsAsync(me, ct));
        }
        var (items, page) = await PageCardsAsync(me, spec, FeedKinds.WireAll, query.Who, query.Cursor, query.CursorText, query.Position,
            query.Limit, ct);
        metrics.FeedServed(clock.GetElapsedTime(started), items.Count, page.Ids.Count);
        return FeedOutcome.Success(new PageDto<OutingCardDto> { Items = items, NextCursor = page.NextCursor }, district);
    }

    // The public events of others the viewer may see: those of his own district, or all with Travel mode.
    private async Task<EventScope> ViewerEventsAsync(Guid me, CancellationToken ct)
    {
        var head = await facts.HeadAsync(me, ct);
        var travelMode = head is not null && seekerLimits.ComputeFrom(head).TravelMode;
        var own = await ownDistrict.OfViewerAsync(head?.Profile?.OwnDistrictId, ct);
        return EventScope.Of(own.District?.Id, travelMode);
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

    // Shared first pages already being read for Home, by page key; MergedAsync takes each one once.
    private readonly Dictionary<string, Task<FeedIdPage>> _started = new(StringComparer.Ordinal);

    public void StartHomePages(EventScope scope, Guid? rideDistrict = null, CancellationToken ct = default)
    {
        List<FeedPageSpec> specs = [RailSpec(FeedSorts.Popular), RailSpec(FeedSorts.Start), FeedPageSpec.LatestEvents(scope)];
        if (rideDistrict is { } district) specs.Add(FeedPageSpec.RidesDistrict(district));
        foreach (var spec in specs) // batch-loop: the Home lists (three, four with a ride district), started together
            _started[spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault)] =
                SharedAsync(spec, FeedKinds.WireAll, null, null, null, OutingLimits.PageDefault, ct);
    }

    private static FeedPageSpec RailSpec(string sort) => sort switch
    {
        FeedSorts.Popular => FeedPageSpec.Popular(null),
        FeedSorts.Start => FeedPageSpec.ByStart(null, OutingLimits.UpcomingDays),
        _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "A rail is popular or start."),
    };

    public async Task<IReadOnlyList<Guid>> RailIdsAsync(Guid me, string sort, int take, CancellationToken ct = default)
    {
        var spec = RailSpec(sort);
        var page = await MergedAsync(me, spec, FeedKinds.WireAll, null, null, null, null, OutingLimits.PageDefault, ct);
        return page.Ids.Take(Math.Max(0, take)).ToList();
    }

    public async Task<IReadOnlyList<Guid>> LatestEventIdsAsync(Guid me, EventScope scope, CancellationToken ct = default)
    {
        var page = await MergedAsync(me, FeedPageSpec.LatestEvents(scope), FeedKinds.WireAll, null, null, null, null, OutingLimits.PageDefault, ct);
        return page.Ids;
    }

    public async Task<IReadOnlyList<Guid>> RideSquadIdsAsync(Guid me, Guid districtId, CancellationToken ct = default)
    {
        var page = await MergedAsync(me, FeedPageSpec.RidesDistrict(districtId), FeedKinds.WireAll, null, null, null, null,
            OutingLimits.PageDefault, ct);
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
        FeedCursor? shared = null, position = null;
        string? sharedText = null;
        if (!string.IsNullOrEmpty(cursor) && !TryReadCursors(cursor, false, null, out shared, out sharedText, out position))
            throw new ArgumentException("Not a feed cursor.", nameof(cursor));
        var (items, page) = await PageCardsAsync(me, FeedPageSpec.District(districtId, null), FeedKinds.WireAll, null, shared, sharedText,
            position, limit, ct);
        return new PageDto<OutingCardDto> { Items = items, NextCursor = page.NextCursor };
    }

    // ---------------------------------------------------------------- one page: shared ids + the viewer's own, then cards

    private async Task<(List<OutingCardDto> Items, FeedIdPage Page)> PageCardsAsync(
        Guid me, FeedPageSpec spec, string kind, string? who, FeedCursor? cursor, string? cursorText, FeedCursor? position, int limit,
        CancellationToken ct)
    {
        // The see-all of the popular rail and "Near <City>" serve 20 at most whatever was asked.
        if (spec.Shape is FeedShape.AllPopular or FeedShape.AllAround) limit = ListPaging.Size(limit);
        var page = await MergedAsync(me, spec, kind, who, cursor, cursorText, position, limit, ct);
        if (page.Ids.Count == 0) return ([], page);
        var rows = await OverlayRowsAsync(me, page.Ids, ct);
        return (await CardsOfAsync(rows, rows.Count > 0 ? rows[0] : new OverlayRow()), page);
    }

    private async Task<FeedIdPage> MergedAsync(
        Guid me, FeedPageSpec spec, string kind, string? who, FeedCursor? cursor, string? cursorText, FeedCursor? position, int limit,
        CancellationToken ct)
    {
        var order = OrderOf(spec.Shape);
        var at = position ?? cursor;
        var first = await (at is null && _started.Remove(spec.Key(kind, who, cursorText, limit), out var started)
            ? started
            : SharedAsync(spec, kind, who, cursor, cursorText, limit, ct));
        var mine = await PersonalAsync(me, spec, at, limit, ct);
        return await FeedMerge.MergeAsync(order, at is null ? null : RankOf(at), cursorText ?? string.Empty, first, mine, limit,
            next => TryReadCursor(next, order == FeedOrder.Popular, spec.WhoResidual, out var following)
                ? SharedAsync(spec, kind, who, following, next, limit, ct)
                : Task.FromResult(FeedIdPage.Empty),
            rank => Sign(order, spec.WhoResidual, rank, (at?.Depth ?? 1) + 1));
    }

    // The public page every viewer shares (a dated page: single flight only, never stored).
    private Task<FeedIdPage> SharedAsync(
        FeedPageSpec spec, string kind, string? who, FeedCursor? cursor, string? cursorText, int limit, CancellationToken ct)
    {
        // A viewer with no district and no Travel mode sees no public events of other people.
        if (spec.Shape == FeedShape.EventsNewest && spec.Events == EventScope.None) return Task.FromResult(FeedIdPage.Empty);
        var depth = cursor?.Depth ?? 1;
        return cache.GetAsync(spec.Key(kind, who, cursorText, limit), Cacheable(spec, depth, limit), _ => LoadPageAsync(spec, cursor, depth, limit), ct);
    }

    private async Task<List<FeedRank>> PersonalAsync(Guid me, FeedPageSpec spec, FeedCursor? at, int limit, CancellationToken ct)
    {
        var ps = Parameters(spec, at, limit, spec.NearEventKeys);
        ps.Add(Uuid("me", me));
        if (spec.Shape == FeedShape.AllPopular)
            ps.Add(new NpgsqlParameter("m", NpgsqlDbType.Smallint) { Value = at?.Members is { } m ? (short)m : DBNull.Value });
        var rows = await db.Database.SqlQueryRaw<PopularRow>(PersonalSql(spec), ps.ToArray()).ToListAsync(ct);
        return rows.Select(r => new FeedRank(DateTime.SpecifyKind(r.SortAt, DateTimeKind.Utc).Ticks, r.Id, r.Members)).ToList();
    }

    // The parameters a public and a personal statement of one list share. eventKeys = the around cities that may carry events.
    private List<NpgsqlParameter> Parameters(FeedPageSpec spec, FeedCursor? cursor, int limit, IReadOnlyList<long>? eventKeys)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        List<NpgsqlParameter> ps =
        [
            At("at", cursor?.At ?? FirstAt(spec.Shape, now)), Uuid("id", cursor?.Id ?? FirstId(spec.Shape)), Int("take", limit + 1),
            new("who", NpgsqlDbType.Text) { Value = (object?)spec.WhoResidual ?? DBNull.Value },
        ];
        if (spec.CityKey is { } city) ps.Add(new NpgsqlParameter("city", NpgsqlDbType.Bigint) { Value = city });
        if (spec.Keys.Count > 0) ps.Add(new NpgsqlParameter("keys", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = spec.Keys.ToArray() });
        if (eventKeys is not null)
            ps.Add(new NpgsqlParameter("eventKeys", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = eventKeys.ToArray() });
        if (spec.Events is { } events)
        {
            ps.Add(new NpgsqlParameter("allEvents", NpgsqlDbType.Boolean) { Value = events.AllEvents });
            ps.Add(new NpgsqlParameter("eventDistrict", NpgsqlDbType.Uuid) { Value = (object?)events.District ?? DBNull.Value });
        }
        if (spec.DistrictId is { } district) ps.Add(Uuid("district", district));
        if (spec.Days is { } days) ps.Add(At("until", IstTime.IstMidnightUtc(IstTime.TodayIst(now).AddDays(days))));
        if (spec.From is { } from && spec.To is { } to)
        {
            ps.Add(new NpgsqlParameter("from", NpgsqlDbType.Date) { Value = from });
            ps.Add(new NpgsqlParameter("to", NpgsqlDbType.Date) { Value = to });
            ps.Add(At("fromAt", IstTime.IstMidnightUtc(from)));
            ps.Add(At("toAt", IstTime.IstMidnightUtc(to.AddDays(1))));
        }
        return ps;
    }

    public static FeedOrder OrderOf(FeedShape shape) => shape switch
    {
        FeedShape.PlansAll or FeedShape.PlansWomen or FeedShape.PlansCity or FeedShape.PlansNear or FeedShape.EventsNewest
            or FeedShape.AllNewest => FeedOrder.Newest,
        FeedShape.AllPopular => FeedOrder.Popular,
        _ => FeedOrder.Soonest,
    };

    private static FeedRank RankOf(FeedCursor c) => new(c.At.Ticks, c.Id, c.Members ?? 0);

    private static string Sign(FeedOrder order, string? who, FeedRank rank, int depth)
        => order == FeedOrder.Popular
            ? KeysetCursor.SignList(OutingFeedKeys.PopularList(who), rank.Members, rank.Ticks, rank.Id, depth)
            : KeysetCursor.Sign(new DateTime(rank.Ticks, DateTimeKind.Utc), rank.Id, depth);

    // One signed cursor: the list cursor of the most-members list, else the (time, id) one.
    public static bool TryReadCursor(string text, bool popular, string? who, out FeedCursor? cursor)
    {
        cursor = null;
        if (popular)
        {
            if (!KeysetCursor.TryReadList(text, OutingFeedKeys.PopularList(who), out var members, out var ticks, out var id, out var depth)
                || members is < 0 or > short.MaxValue || ticks < 0 || ticks > DateTime.MaxValue.Ticks)
                return false;
            cursor = new FeedCursor(new DateTime(ticks, DateTimeKind.Utc), id, depth, (int)members);
            return true;
        }
        if (!KeysetCursor.TryRead(text, out var at, out var after, out var page)) return false;
        cursor = new FeedCursor(at, after, page);
        return true;
    }

    public static bool TryReadCursors(
        string raw, bool popular, string? who, out FeedCursor? shared, out string? sharedText, out FeedCursor? position)
    {
        shared = null;
        sharedText = null;
        position = null;
        if (!FeedMerge.TrySplit(raw, out var page, out var at))
        {
            if (!TryReadCursor(raw, popular, who, out shared)) return false;
            sharedText = raw;
            return true;
        }
        if (!TryReadCursor(at, popular, who, out position)) return false;
        if (page.Length == 0) return true;
        if (!TryReadCursor(page, popular, who, out shared)) return false;
        sharedText = page;
        return true;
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

    // Only a plan or a ride made on a spot says so; PlaceName of a plan or a ride is that spot's name.
    public static OutingSpotDto? SpotOf(string? kind, string? placeRef, string? placeName)
        => kind is not null && OutingKinds.HasDestination(kind) && placeRef is not null && placeName is not null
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

    public async Task WarmAsync(int topDistricts, CancellationToken ct)
    {
        var plans = new FeedQuery(OutingKinds.Plan, null, null, false, null, null, OutingLimits.PageDefault);
        await cache.WarmAsync(OutingFeedKeys.Page(OutingKinds.Plan, OutingFeedKeys.ScopeAll, null, null, OutingLimits.PageDefault),
            _ => LoadPageAsync(FeedPageSpec.Of(plans, []), null, 1, OutingLimits.PageDefault), ct);

        foreach (var spec in WarmMixedSpecs) // batch-loop: three first pages, once at startup
            await WarmSpecAsync(spec, ct);

        var districts = await db.Database.SqlQueryRaw<Guid>(TopEventDistrictsSql, Int("take", topDistricts)).ToListAsync(ct);
        foreach (var district in districts) // batch-loop: at most 2 x topDistricts (20) first pages, once at startup
        {
            await WarmSpecAsync(FeedPageSpec.District(district, null), ct);
            await WarmSpecAsync(FeedPageSpec.LatestEvents(EventScope.InDistrict(district)), ct);
        }

        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IDestinationCounts>() is { } destinations) await destinations.TopAsync(ct);
    }

    private Task WarmSpecAsync(FeedPageSpec spec, CancellationToken ct)
        => cache.WarmAsync(spec.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault),
            _ => LoadPageAsync(spec, null, 1, OutingLimits.PageDefault), ct);

    public static readonly IReadOnlyList<FeedPageSpec> WarmMixedSpecs =
    [
        FeedPageSpec.ByStart(null, OutingLimits.UpcomingDays), FeedPageSpec.Popular(null),
        FeedPageSpec.LatestEvents(EventScope.All),
    ];

    private async Task<FeedIdPage> LoadPageAsync(FeedPageSpec spec, FeedCursor? cursor, int depth, int limit)
    {
        var popular = spec.Shape == FeedShape.AllPopular;
        var afterMembers = popular ? cursor?.Members : null;
        var ps = Parameters(spec, cursor, limit, spec.EventKeys);
        if (afterMembers is { } m) ps.Add(new NpgsqlParameter("m", NpgsqlDbType.Smallint) { Value = (short)m });
        var sql = spec.Shape switch
        {
            FeedShape.PlansWomen => PlansWomenSql,
            FeedShape.PlansCity => PlansCitySql,
            FeedShape.PlansNear => PlansNearSql,
            FeedShape.EventsNear => EventsNearSql,
            FeedShape.AllByStart => spec.Days is null ? AllByStartSql : AllByStartWithinSql,
            FeedShape.AllPopular => afterMembers switch { null => AllPopularSql, 0 => AllPopularNewSql, _ => AllPopularAfterSql },
            FeedShape.AllAround => spec.HasDates ? AllKeysDatesSql : AllKeysSql,
            FeedShape.AllCity => spec.HasDates ? AllCityDatesSql : AllCitySql,
            FeedShape.EventsDistrict => EventsDistrictSql,
            FeedShape.EventsNewest => spec.DistrictId is null ? EventsNewestSql : EventsNewestDistrictSql,
            FeedShape.RidesAll => RidesAllSql,
            FeedShape.RidesCity => RidesCitySql,
            FeedShape.RidesDistrict => RidesDistrictSql,
            FeedShape.AllNewest => AllNewestSql,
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
            return new FeedIdPage(top.Select(r => r.Id).ToList(), after)
            {
                Keys = top.Select(r => new FeedSortKey(DateTime.SpecifyKind(r.SortAt, DateTimeKind.Utc).Ticks, r.Members)).ToList(),
            };
        }
        var rows = await pageDb.Database.SqlQueryRaw<IdRow>(sql, ps.ToArray()).ToListAsync(CancellationToken.None);
        metrics.PageQuery();
        var take = rows.Take(limit).ToList();
        var next = rows.Count > limit && take.Count > 0 ? KeysetCursor.Sign(take[^1].SortAt, take[^1].Id, depth + 1) : null;
        return new FeedIdPage(take.Select(r => r.Id).ToList(), next)
        {
            Keys = take.Select(r => new FeedSortKey(DateTime.SpecifyKind(r.SortAt, DateTimeKind.Utc).Ticks, 0)).ToList(),
        };
    }

    // Newest-first shapes start above every row; soonest-first shapes below every row, AllByStart at 00:00 IST today.
    public static DateTime FirstAt(FeedShape shape, DateTime nowUtc) => shape switch
    {
        FeedShape.PlansAll or FeedShape.PlansWomen or FeedShape.PlansCity or FeedShape.PlansNear or FeedShape.EventsNewest
            or FeedShape.AllNewest => NewestAt,
        FeedShape.AllByStart => IstTime.IstMidnightUtc(IstTime.TodayIst(nowUtc)),
        _ => OldestAt,
    };

    public static Guid FirstId(FeedShape shape)
        => shape is FeedShape.PlansAll or FeedShape.PlansWomen or FeedShape.PlansCity or FeedShape.PlansNear or FeedShape.EventsNewest
               or FeedShape.AllNewest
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

    // A list card (an open row, so never read-only or locked) with its real visibility. The viewer's own one has the owner shape.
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
            MeetName = r.Kind == OutingKinds.Ride ? r.MeetName : null,
            Seats = seats,
            SeatsLeft = Math.Max(0, seats - members),
            GoingCount = members + 1,
            JoinGender = r.JoinGender ?? JoinGenders.Anyone,
            Visibility = OutingVisibilities.ToWire(r.Visibility ?? OutingVisibilities.InviteOnly),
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
        if (r.Kind is not null && OutingKinds.IsTimed(r.Kind))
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
        public string? MeetName { get; set; }
        public short? Seats { get; set; }
        public short? MemberCount { get; set; }
        public string? JoinGender { get; set; }
        public string? Visibility { get; set; }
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

public sealed record FeedQuery(
    string Kind, long? CityKey, string? Who, bool Near, FeedCursor? Cursor, string? CursorText, int Limit,
    string? Sort = null, DateOnly? From = null, DateOnly? To = null, Guid? DistrictId = null, bool Around = false, int? Days = null,
    FeedCursor? Position = null);

public enum FeedShape
{
    PlansAll,
    PlansWomen,
    PlansCity,
    PlansNear,
    EventsNear,
    AllByStart,
    AllPopular,
    AllCity,
    EventsDistrict,
    AllAround,
    EventsNewest,
    RidesAll,
    RidesCity,
    RidesDistrict,
    AllNewest,
}

public sealed record FeedPageSpec(
    FeedShape Shape, string Scope, long? CityKey, IReadOnlyList<long> Keys, string? WhoResidual,
    EventScope? Events = null, Guid? DistrictId = null, DateOnly? From = null, DateOnly? To = null,
    IReadOnlyList<long>? EventKeys = null, int? Days = null, IReadOnlyList<long>? NearEventKeys = null)
{
    public bool HasDates => From is not null && To is not null;

    // The Upcoming (plans and rides) and Trending (plans only) lists, the same page for every viewer.
    public static FeedPageSpec ByStart(string? who, int? days = null)
        => new(FeedShape.AllByStart, OutingFeedKeys.ScopeAll, null, [], who, Days: days);

    public static FeedPageSpec Popular(string? who)
        => new(FeedShape.AllPopular, OutingFeedKeys.ScopeAll, null, [], who);

    // The event part of the page key of the plans-only lists.
    public const string PlansOnlyKeyPart = "p";

    public static FeedPageSpec District(Guid districtId, string? who)
        => new(FeedShape.EventsDistrict, OutingFeedKeys.DistrictScope(districtId), null, [], who, null, districtId);

    // The newest events of the scope: one page per district and one of everywhere, the same for every viewer of that scope.
    public static FeedPageSpec LatestEvents(EventScope events)
        => new(FeedShape.EventsNewest, OutingFeedKeys.LatestScope(events.KeyPart), null, [], null, events, events.District);

    // "Near <City>": public events only of the cities inside the events radius that are also in the viewer's event scope.
    public static FeedPageSpec Around(FeedQuery q, EventScope viewer, IReadOnlyList<long> planKeys, IReadOnlyList<long> nearEventKeys)
        => new(FeedShape.AllAround, OutingFeedKeys.AroundScope(q.CityKey!.Value), null, planKeys, q.Who, viewer, null,
            q.From, q.To, viewer == EventScope.None ? [] : nearEventKeys, null, nearEventKeys);

    // kind=all: a city list (public events of that city only inside the viewer's scope), else popular or soonest (plans only).
    public static FeedPageSpec Mixed(FeedQuery q, EventScope viewer)
    {
        if (q.CityKey is { } city)
            return new FeedPageSpec(FeedShape.AllCity, OutingFeedKeys.CityScope(city), city, [], q.Who, viewer, null, q.From, q.To);
        return q.Sort == FeedSorts.Popular ? Popular(q.Who) : ByStart(q.Who, q.Days);
    }

    // Join a Trip "All": plans and rides of all India and the public events of one district (or none), newest created first.
    public static FeedPageSpec Newest(string? who, EventScope events)
        => events.AllEvents
            ? throw new ArgumentException("The All list holds the events of one district at most.", nameof(events))
            : new(FeedShape.AllNewest, OutingFeedKeys.ScopeAll, null, [], who, events);

    // The page key. A dated key only names the per-process single flight: such a page is never written to the store.
    public string Key(string kind, string? who, string? cursor, int limit) => Shape switch
    {
        FeedShape.AllByStart => OutingFeedKeys.Mixed(FeedSorts.Start, Scope, PlansOnlyKeyPart, who, cursor, limit) + DaysPart,
        FeedShape.AllPopular => OutingFeedKeys.Mixed(FeedSorts.Popular, Scope, PlansOnlyKeyPart, who, cursor, limit),
        FeedShape.AllCity or FeedShape.AllAround => OutingFeedKeys.Mixed(FeedSorts.Start, Scope, Events!.KeyPart, who, cursor, limit) + DatesPart,
        FeedShape.AllNewest => OutingFeedKeys.Mixed(FeedSorts.New, Scope, Events!.KeyPart, who, cursor, limit),
        FeedShape.EventsDistrict or FeedShape.EventsNewest => OutingFeedKeys.Page(OutingKinds.Event, Scope, who, cursor, limit),
        FeedShape.RidesAll or FeedShape.RidesCity or FeedShape.RidesDistrict => OutingFeedKeys.Page(OutingKinds.Ride, Scope, who, cursor, limit),
        _ => OutingFeedKeys.Page(kind, Scope, who, cursor, limit),
    };

    private string DaysPart => Days is { } days ? ":d" + days.ToString(CultureInfo.InvariantCulture) : string.Empty;

    private string DatesPart => HasDates
        ? ":f" + From!.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ":t" + To!.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
        : string.Empty;

    // Events near a city stay inside one district: two viewers of one city may be gated to different districts.
    public static FeedPageSpec EventsNear(FeedQuery q, IReadOnlyList<long> nearKeys, Guid district)
        => new(FeedShape.EventsNear, OutingFeedKeys.NearScope(q.CityKey!.Value) + ":" + OutingFeedKeys.DistrictScope(district), null,
            nearKeys, q.Who, null, district);

    // kind=ride: all India, or one destination city; soonest start first. No district, near, around or dates.
    public static FeedPageSpec Rides(FeedQuery q)
        => q.CityKey is { } city
            ? new FeedPageSpec(FeedShape.RidesCity, OutingFeedKeys.CityScope(city), city, [], q.Who)
            : new FeedPageSpec(FeedShape.RidesAll, OutingFeedKeys.ScopeAll, null, [], q.Who);

    // "Ride Squads Near You": the public rides that meet in one district, the same page for every viewer of that district.
    public static FeedPageSpec RidesDistrict(Guid districtId)
        => new(FeedShape.RidesDistrict, OutingFeedKeys.DistrictScope(districtId), null, [], null, null, districtId);

    // The kind=plan shapes (a ride query is served by Rides).
    public static FeedPageSpec Of(FeedQuery q, IReadOnlyList<long> nearKeys)
    {
        if (q.Kind == OutingKinds.Event) throw new ArgumentException("Events are served by district.", nameof(q));
        if (q.Kind == OutingKinds.Ride) return Rides(q);
        if (q.Near) return new FeedPageSpec(FeedShape.PlansNear, OutingFeedKeys.NearScope(q.CityKey!.Value), null, nearKeys, q.Who);
        if (q.CityKey is { } city) return new FeedPageSpec(FeedShape.PlansCity, OutingFeedKeys.CityScope(city), city, [], q.Who);
        return q.Who == JoinGenders.Women
            ? new FeedPageSpec(FeedShape.PlansWomen, OutingFeedKeys.ScopeAll, null, [], null)
            : new FeedPageSpec(FeedShape.PlansAll, OutingFeedKeys.ScopeAll, null, [], q.Who);
    }
}

// District = the district of a kind=event page (null: none), else unused.
public sealed record FeedOutcome(PageDto<OutingCardDto>? Page, string? ErrorType, object? ErrorData, DistrictRefDto? District = null)
{
    public bool Ok => Page is not null;

    public static FeedOutcome Success(PageDto<OutingCardDto> page, DistrictRefDto? district = null) => new(page, null, null, district);

    public static FeedOutcome Fail(string type, object? data = null) => new(null, type, data);

    public static FeedOutcome Plus(string feature, SeekerLimits limits)
        => Fail(SocialErrorTypes.PlusRequired, new { feature, canUpgrade = limits.CanUpgrade, planState = limits.PlanState });
}
