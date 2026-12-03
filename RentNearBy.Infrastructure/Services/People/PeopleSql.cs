using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Infrastructure.Services.People;

// The ONE discoverable-person rule of every people list and the statements built on it. Every fragment is composed from the
// existing helpers and from constants; arguments are aliases and parameter names, never values.
// Aliases: u = "Users", p = "UserProfiles" (inner join: no profile = not listed). Parameters: @me, @ym (IST year * 12 + month).
public static class PeopleSql
{
    public const int MyOutingsMax = 20;

    private const string NoDate = "DATE '0001-01-01'";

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

    public static readonly string DistrictPoolSql = $"""
        SELECT p."UserId" AS "Value" FROM "UserProfiles" p JOIN "Users" u ON u."Id" = p."UserId"
        WHERE {NearFresh} AND {Shared("u", "p")}
        ORDER BY p."LastDistrictAt" DESC, p."UserId" LIMIT {OutingLimits.PeopleNearPoolMax}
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

    // People Near You over the ids of the district pool. @after, @afterDay, @afterAt = the sort position the last row of the
    // page before HAD (all null = first page); it comes from the signed cursor, never from that person's live row.
    public static readonly string NearOverlaySql = $"""
        SELECT {FriendDb.PersonColumns("u", "p")}, p."LastDistrictAt" AS "DistrictAt"
        FROM unnest(@ids) AS i(id)
        JOIN "Users" u ON u."Id" = i.id
        JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE {Discoverable("u", "p")} AND {NearFresh}
          AND (@after::uuid IS NULL
               OR (COALESCE(p."LastActiveDate", {NoDate}), p."LastDistrictAt") < (COALESCE(@afterDay::date, {NoDate}), @afterAt::timestamptz)
               OR ((COALESCE(p."LastActiveDate", {NoDate}), p."LastDistrictAt") = (COALESCE(@afterDay::date, {NoDate}), @afterAt::timestamptz)
                   AND p."UserId" > @after::uuid))
        ORDER BY p."LastActiveDate" DESC NULLS LAST, p."LastDistrictAt" DESC, p."UserId"
        LIMIT @take
        """;

    // People going to a city: owners and Joined members of the first public plans of the city the viewer's own feed shows,
    // one row per person with the dates of his earliest plan. No trip id is selected.
    public static readonly string GoingSql = $"""
        WITH src AS (
          SELECT t."Id", t."OwnerUserId", t."DateMode", t."StartDate", t."EndDate", t."WindowMonths", t."WindowUntil", t."FeedAt"
          FROM "Trips" t
          JOIN "Users" o ON o."Id" = t."OwnerUserId" AND {SocialSql.ActiveSeeker("o")}
          WHERE t."CityKey" = @city AND t."Kind" = '{OutingKinds.Plan}' AND {OutingSql.LivePublic("t")}
            AND (@from::date IS NULL
                 OR (t."DateMode" = '{OutingDateModes.Exact}' AND t."StartDate" <= @to::date AND t."EndDate" >= @from::date)
                 OR (t."DateMode" = '{OutingDateModes.Rough}' AND t."WindowUntil" >= @from::date))
            AND {SourceFor("t")}
            AND {OutingSql.NotBlocked("t", "@me")} AND {OutingSql.NoBlockWithMembers("t", "@me")}
          ORDER BY t."FeedAt", t."Id" LIMIT {OutingLimits.PeopleGoingSourceOutings}),
        ppl AS (
          SELECT DISTINCT ON (x.uid) x.uid, s."DateMode", s."StartDate", s."EndDate", s."WindowMonths", s."WindowUntil"
          FROM src s
          CROSS JOIN LATERAL (
            SELECT s."OwnerUserId" AS uid
            UNION ALL
            SELECT gm."UserId" FROM "TripMembers" gm WHERE gm."TripId" = s."Id" AND gm."Status" = '{TripMemberStatuses.Joined}') x
          WHERE x.uid IS NOT NULL
          ORDER BY x.uid, s."FeedAt", s."Id")
        SELECT {FriendDb.PersonColumns("u", "p")},
               g."DateMode", g."StartDate", g."EndDate", g."WindowMonths", g."WindowUntil", p."EventCityKey" AS "EventCityKey",
               (count(*) OVER ())::int AS "Total"
        FROM ppl g
        JOIN "Users" u ON u."Id" = g.uid
        JOIN "UserProfiles" p ON p."UserId" = u."Id"
        WHERE {Discoverable("u", "p")}
          AND (@since::date IS NULL OR p."LastActiveDate" >= @since::date)
          AND (@gender::text IS NULL OR p."Gender" = @gender::text)
          AND (@ageMin::int IS NULL OR {Age("p")} >= @ageMin::int)
          AND (@ageMax::int IS NULL OR {Age("p")} <= @ageMax::int)
        ORDER BY p."LastActiveDate" DESC NULLS LAST, u."Id"
        LIMIT @take
        """;
}
