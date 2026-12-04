using System.Globalization;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Paging;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Infrastructure.Services.People;

// The ONE discoverable-person rule of every people list and the statements built on it. Every fragment is composed from the
// existing helpers and from constants; arguments are aliases and parameter names, never values.
// Aliases: u = "Users", p = "UserProfiles" (inner join: no profile = not listed). Parameters: @me, @ym (IST year * 12 + month).
public static class PeopleSql
{
    public const int MyOutingsMax = 20;

    // Whole years from the stored birth month and year, the SQL twin of OutingClock.Age.
    public static string Age(string profile) => $"""((@ym - ({profile}."BirthYear" * 12 + {profile}."BirthMonth")) / 12)""";

    // The index predicate of ix_userprofiles_state_active / ix_userprofiles_active, repeated as written there.
    public static string OpenProfile(string profile) => $"""NOT {profile}."IsPrivate" AND {profile}."GenderReviewAt" IS NULL""";

    // The part of the rule that is the same for every viewer (a shared pool applies only this).
    public static string Shared(string user, string profile) => $"""
        {SocialSql.ActiveSeeker(user)} AND btrim(COALESCE({user}."Name", '')) <> ''
        AND {OpenProfile(profile)}
        AND ({user}."FriendRequestsHeldUntil" IS NULL OR {user}."FriendRequestsHeldUntil" <= now())
        AND {Age(profile)} >= {OutingLimits.PeopleAgeMin}
        """;

    // The part that depends on the viewer.
    public static string ForViewer(string user) => $"""{user}."Id" <> @me AND NOT {SocialSql.BlockedEitherWay("@me", user + ".\"Id\"")}""";

    // The whole rule; every per-viewer statement re-checks it, so a cached id never outlives a block or a privacy change.
    public static string Discoverable(string user, string profile) => $"{Shared(user, profile)} AND {ForViewer(user)}";

    // Friend, or a request between the two that still reads as waiting to its sender.
    public static string Connected(string user) => $"""
        ({FriendSql.AreFriends("@me", user + ".\"Id\"")}
         OR EXISTS (SELECT 1 FROM {FriendSql.FriendRequests} fr
                    WHERE fr."PairLowId" = LEAST(@me, {user}."Id") AND fr."PairHighId" = GREATEST(@me, {user}."Id")
                      AND {FriendDb.WaitingFilter("fr.")} AND fr."ExpiresAt" > now()))
        """;

    // Z16: a gender-limited outing is a source only for a viewer who could join it (@women / @men computed from the viewer).
    public static string SourceFor(string trip) => $"""
        ({trip}."JoinGender" = '{JoinGenders.Anyone}' OR ({trip}."JoinGender" = '{JoinGenders.Women}' AND @women)
         OR ({trip}."JoinGender" = '{JoinGenders.Men}' AND @men))
        """;

    // ------------------------------------------------------------------ shared id pools (the same for every viewer)

    public static readonly string StatePoolSql = $"""
        SELECT p."UserId" AS "Value" FROM "UserProfiles" p JOIN "Users" u ON u."Id" = p."UserId"
        WHERE p."HomeStateName" = @state AND p."LastActiveDate" IS NOT NULL AND {Shared("u", "p")}
        ORDER BY p."LastActiveDate" DESC, p."UserId" LIMIT {OutingLimits.RecommendedPoolMax}
        """;

    public static readonly string AllPoolSql = $"""
        SELECT p."UserId" AS "Value" FROM "UserProfiles" p JOIN "Users" u ON u."Id" = p."UserId"
        WHERE p."LastActiveDate" IS NOT NULL AND {Shared("u", "p")}
        ORDER BY p."LastActiveDate" DESC, p."UserId" LIMIT {OutingLimits.RecommendedPoolMax}
        """;

    private static readonly string NearFresh =
        $"""p."LastDistrictId" = @district AND p."LastDistrictAt" > now() - {FriendDb.Days(TimeSpan.FromDays(OutingLimits.PeopleNearDays))}""";

    // The ranked list of one district, the same for every viewer (the viewer's rules are in NearOverlaySql): every fresh
    // discoverable person, with the values a page cursor is made of.
    public static readonly string DistrictRankSql = $"""
        SELECT p."UserId" AS "UserId", p."LastActiveDate" AS "LastActiveDate", p."LastDistrictAt" AS "LastDistrictAt"
        FROM "UserProfiles" p JOIN "Users" u ON u."Id" = p."UserId"
        WHERE {NearFresh} AND {Shared("u", "p")}
        ORDER BY p."LastActiveDate" DESC NULLS LAST, p."LastDistrictAt" DESC, p."UserId" LIMIT {RankedListCache.MaxRows}
        """;

    // The locked "near you" count: ids only, no order, stops at the cap.
    public static readonly string NearLockedSql = $"""
        SELECT p."UserId" AS "Value" FROM "UserProfiles" p JOIN "Users" u ON u."Id" = p."UserId"
        WHERE {NearFresh} AND {Shared("u", "p")} AND p."UserId" <> @me
        LIMIT @take
        """;

    // ------------------------------------------------------------------ per-viewer statements

    // Recommended Travellers. Candidates (pool + friends of my friends + people of my live outings) are capped BEFORE any
    // profile or block join.
    public static readonly string RecommendedSql = $"""
        WITH myf AS (
          SELECT f."FriendUserId" AS id FROM {FriendSql.Friendships} f WHERE f."UserId" = @me
          ORDER BY f."CreatedAt" DESC LIMIT {OutingLimits.RecommendedFriendsMax}),
        fof AS (
          SELECT x.id, count(*)::int AS mutual FROM myf
          CROSS JOIN LATERAL (
            SELECT g."FriendUserId" AS id FROM {FriendSql.Friendships} g WHERE g."UserId" = myf.id
            ORDER BY g."CreatedAt" DESC LIMIT {OutingLimits.RecommendedFriendsOfFriendMax}) x
          WHERE x.id <> @me AND NOT EXISTS (SELECT 1 FROM myf k WHERE k.id = x.id)
          GROUP BY x.id),
        mine AS (
          (SELECT t."Id" AS id, t."OwnerUserId" AS owner FROM "Trips" t
           WHERE t."OwnerUserId" = @me AND {OutingSql.Active("t")} LIMIT {MyOutingsMax})
          UNION ALL
          (SELECT t."Id", t."OwnerUserId" FROM "TripMembers" jm JOIN "Trips" t ON t."Id" = jm."TripId"
           WHERE jm."UserId" = @me AND jm."Status" = '{TripMemberStatuses.Joined}' AND {OutingSql.Active("t")}
           ORDER BY jm."JoinedAt" DESC LIMIT {MyOutingsMax})),
        outp AS (
          SELECT DISTINCT q.id FROM (
            SELECT mt.owner AS id FROM mine mt WHERE mt.owner IS NOT NULL
            UNION ALL
            SELECT om."UserId" FROM mine mt JOIN "TripMembers" om ON om."TripId" = mt.id AND om."Status" = '{TripMemberStatuses.Joined}') q
          WHERE q.id <> @me
          LIMIT {OutingLimits.RecommendedOutingPeopleMax}),
        cand AS (
          SELECT c.id, max(c.mutual) AS mutual, bool_or(c.outing) AS outing FROM (
            SELECT fof.id, fof.mutual, FALSE AS outing FROM fof
            UNION ALL SELECT outp.id, 0, TRUE FROM outp
            UNION ALL SELECT x.id, 0, FALSE FROM unnest(@pool) AS x(id)) c
          GROUP BY c.id
          ORDER BY max(c.mutual) DESC, bool_or(c.outing) DESC, c.id
          LIMIT {OutingLimits.RecommendedCandidatesMax})
        SELECT {FriendDb.PersonColumns("u", "p")}
        FROM cand c
        JOIN "Users" u ON u."Id" = c.id
        JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE {Discoverable("u", "p")} AND NOT {Connected("u")}
        ORDER BY CASE WHEN c.mutual > 0 THEN 0 WHEN c.outing THEN 1
                      WHEN @city::text IS NOT NULL AND p."HomeCityName" = @city AND p."HomeStateName" IS NOT DISTINCT FROM @state::text THEN 2
                      WHEN @state::text IS NOT NULL AND p."HomeStateName" = @state THEN 3 ELSE 4 END,
                 p."LastActiveDate" DESC NULLS LAST, (u."ProfilePhotoUrl" IS NULL), md5(@me::text || u."Id"::text)
        LIMIT {OutingLimits.RecommendedHomeMax}
        """;

    public static readonly string ExploreSql = $"""
        SELECT {FriendDb.PersonColumns("u", "p")}
        FROM unnest(@pool) AS i(id)
        JOIN "Users" u ON u."Id" = i.id
        JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE {Discoverable("u", "p")} AND NOT {Connected("u")}
        ORDER BY p."LastActiveDate" DESC NULLS LAST, u."Id"
        LIMIT {OutingLimits.RailMax}
        """;

    // The cards of one slice of the district's ranked list; the caller keeps the list order.
    public static readonly string NearOverlaySql = $"""
        SELECT {FriendDb.PersonColumns("u", "p")}
        FROM unnest(@ids) AS i(id)
        JOIN "Users" u ON u."Id" = i.id
        JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE {Discoverable("u", "p")} AND {NearFresh}
        """;

    // ------------------------------------------------------------------ Friends Explore, open viewer (keyset over everybody)

    // One index range of ix_userprofiles_active (LastActiveDate DESC, UserId). The ORDER BY is the index order as written:
    // adding NULLS LAST would sort the whole table. Rows the filters drop are walked over.
    private static string ExploreRange(string range) => $"""
        SELECT {FriendDb.PersonColumns("u", "p")}
        FROM "Users" u
        JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE p."LastActiveDate" IS NOT NULL{range} AND {Discoverable("u", "p")} AND NOT {Connected("u")}
        ORDER BY p."LastActiveDate" DESC, p."UserId"
        LIMIT @take
        """;

    private const string RestOfDay = """ AND p."LastActiveDate" = @day AND p."UserId" > @id""";
    private const string OlderDays = """ AND p."LastActiveDate" < @day""";
    private const string FirstPlans = """ ORDER BY t."FeedAt", t."Id" LIMIT """;

    public static readonly string ExploreFirstSql = ExploreRange("");

    // The rows after (@day, @id): the rest of that day, then the older days. Two ranges, never an OR.
    public static readonly string ExploreAfterSql = $"""
        SELECT * FROM (
          ({ExploreRange(RestOfDay)})
          UNION ALL
          ({ExploreRange(OlderDays)})) x
        ORDER BY x."LastActiveDate" DESC, x."UserId"
        LIMIT @take
        """;

    // ------------------------------------------------------------------ people going to a city

    // The ONE rule of a source plan, shared by the list statements and the per-page card statement.
    private static string GoingOwner(string trip) =>
        $"""JOIN "Users" o ON o."Id" = {trip}."OwnerUserId" AND {SocialSql.ActiveSeeker("o")}""";

    private static string GoingPlan(string trip) => $"""
        {trip}."CityKey" = @city AND {trip}."Kind" = '{OutingKinds.Plan}' AND {OutingSql.LivePublic(trip)}
        AND (@from::date IS NULL
             OR ({trip}."DateMode" = '{OutingDateModes.Exact}' AND {trip}."StartDate" <= @to::date AND {trip}."EndDate" >= @from::date)
             OR ({trip}."DateMode" = '{OutingDateModes.Rough}' AND {trip}."WindowUntil" >= @from::date))
        AND {SourceFor(trip)}
        AND {OutingSql.NotBlocked(trip, "@me")} AND {OutingSql.NoBlockWithMembers(trip, "@me")}
        """;

    // Owners and Joined members of the public plans of the city the viewer's own feed shows, one row per person; g holds
    // the dates of his earliest plan. No trip id is selected. An empty sourceLimit reads every such plan of the city.
    private static string Going(string columns, string sourceLimit, string limit) => $"""
        WITH src AS (
          SELECT t."Id", t."OwnerUserId", t."DateMode", t."StartDate", t."EndDate", t."WindowMonths", t."WindowUntil", t."FeedAt"
          FROM "Trips" t
          {GoingOwner("t")}
          WHERE {GoingPlan("t")}{sourceLimit}),
        ppl AS (
          SELECT DISTINCT ON (x.uid) x.uid, s."DateMode", s."StartDate", s."EndDate", s."WindowMonths", s."WindowUntil"
          FROM src s
          CROSS JOIN LATERAL (
            SELECT s."OwnerUserId" AS uid
            UNION ALL
            SELECT gm."UserId" FROM "TripMembers" gm WHERE gm."TripId" = s."Id" AND gm."Status" = '{TripMemberStatuses.Joined}') x
          WHERE x.uid IS NOT NULL
          ORDER BY x.uid, s."FeedAt", s."Id")
        SELECT {columns}
        FROM ppl g
        JOIN "Users" u ON u."Id" = g.uid
        JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE {Discoverable("u", "p")}
          AND (@since::date IS NULL OR p."LastActiveDate" >= @since::date)
          AND (@gender::text IS NULL OR p."Gender" = @gender::text)
          AND (@ageMin::int IS NULL OR {Age("p")} >= @ageMin::int)
          AND (@ageMax::int IS NULL OR {Age("p")} <= @ageMax::int)
        ORDER BY p."LastActiveDate" DESC NULLS LAST, u."Id"
        LIMIT {limit}
        """;

    // The locked viewer: the first plans of the city only, and only as many people as are shown or counted.
    public static readonly string GoingSql = Going(
        FriendDb.PersonColumns("u", "p") + """, g."DateMode", g."StartDate", g."EndDate", g."WindowMonths", g."WindowUntil" """,
        FirstPlans + OutingLimits.PeopleGoingSourceOutings.ToString(CultureInfo.InvariantCulture),
        "@take");

    // The open viewer's ranked list only orders; cards and dates come from GoingCardSql.
    public static readonly string GoingRankSql = Going(
        """
        u."Id" AS "UserId", p."LastActiveDate" AS "LastActiveDate", p."EventCityKey" AS "EventCityKey"
        """,
        "",
        RankedListCache.MaxRows.ToString(CultureInfo.InvariantCulture));

    private const string PlanDates = """t."Id", t."FeedAt", t."DateMode", t."StartDate", t."EndDate", t."WindowMonths", t."WindowUntil" """;

    // Re-checks the source rule per id (the ranked list is cached); two index ranges, never an OR.
    public static readonly string GoingCardSql = $"""
        SELECT {FriendDb.PersonColumns("u", "p")}, s."DateMode", s."StartDate", s."EndDate", s."WindowMonths", s."WindowUntil"
        FROM unnest(@ids) AS i(id)
        JOIN "Users" u ON u."Id" = i.id
        JOIN "UserProfiles" p ON p."UserId" = u."Id"
        CROSS JOIN LATERAL (
          SELECT x."DateMode", x."StartDate", x."EndDate", x."WindowMonths", x."WindowUntil"
          FROM (
            (SELECT {PlanDates}
             FROM "Trips" t
             {GoingOwner("t")}
             WHERE t."OwnerUserId" = u."Id" AND {GoingPlan("t")})
            UNION ALL
            (SELECT {PlanDates}
             FROM "TripMembers" gm
             JOIN "Trips" t ON t."Id" = gm."TripId"
             {GoingOwner("t")}
             WHERE gm."UserId" = u."Id" AND gm."Status" = '{TripMemberStatuses.Joined}' AND {GoingPlan("t")})) x
          ORDER BY x."FeedAt", x."Id"
          LIMIT 1) s
        WHERE {Discoverable("u", "p")}
        """;
}
