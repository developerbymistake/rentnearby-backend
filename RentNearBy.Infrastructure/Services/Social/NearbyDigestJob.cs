using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Outings.OutingParams;

namespace RentNearBy.Infrastructure.Services.Social;

// Owner orders 2026-11-27 (post_notify/SPEC.md 3, 5): ONE morning push at 07:00 IST that merges every new public plan or event
// near a traveller. The run works in chunks of pending outings, one short statement (= one transaction) per chunk: it picks the
// outings that are live public (OutingSql.LivePublic: never a friends or private one, never locked or hidden) and were created
// before today's 07:00 IST (ix_trips_nearby_pending), re-checked (starts within 60 days, seats left, fewer than 50 waiting
// requests, a public owner who fits the join gender), and per outing reads the travellers whose last district is within 150 km
// (district centroid, computed once per run; the outing's own district always counts), nearest district first, at most
// NearbyPoolPerDistrict per district, applies the switch, the gender rule, blocks with the owner, members and requesters and
// stops at NearbyPerPostMax, writes one bell row per (traveller, outing) and marks the outings done. After the last chunk one
// push per traveller (key nearby:{user}:{yyyyMMdd}) counts ALL his bell rows of the morning, paced over 15 minutes with
// NextAttemptAt: a second run, a crash or a restart never sends twice. A failed chunk throws: earlier chunks stay, no push is
// sent, and the job runner tries again (it marks the day only on success).
// Outside 07:00-21:00 IST nothing is sent (catch-up). An outing still pending 7 days after creation is closed without a send.
// Owner decision 3 (2026-12-02): only travellers whose SeekerNearMe switch is on get it (SeekerLimitsService.Compute rule).
public sealed class NearbyDigestJob(
    ApplicationDbContext db, INoticeWriter notices, SeekerPlanInputs plans, TimeProvider clock, ILogger<NearbyDigestJob> logger)
    : IBuddyFeatureJob
{
    public string Name => "social-nearby-digest";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public TimeOnly? DailyAtIst => PostNotifyRules.DigestAtIst;

    public const int MaxChunksPerRun = PostNotifyRules.NearbyPostsPerRun / PostNotifyRules.NearbyPostsPerChunk;

    private const string SeekerActive = """o."IsActive" AND o."RoleId" = """ + TravellerOnly.SeekerRoleSql;
    private const string TravellerActive = """u."IsActive" AND u."RoleId" = """ + TravellerOnly.SeekerRoleSql;

    internal static readonly string ExpireSql = $"""
        UPDATE "Trips" t SET "NearbyNotifiedAt" = now()
        WHERE t."Visibility" = '{OutingVisibilities.Public}' AND t."State" = '{OutingStates.Active}'
          AND t."NearbyNotifiedAt" IS NULL AND t."CreatedAt" < @stale
        """;

    // Once per run: the districts that hold fresh opted-in travellers, with their centroid.
    internal const string AreasSql = """
        SELECT d."Id", ST_X(ST_Centroid(d."Boundary")) AS "Lng", ST_Y(ST_Centroid(d."Boundary")) AS "Lat"
        FROM "Districts" d
        WHERE d."Boundary" IS NOT NULL
          AND d."Id" IN (SELECT pr."LastDistrictId" FROM "UserProfiles" pr
                         WHERE pr."NotifyNearbyTrips" AND pr."LastDistrictId" IS NOT NULL AND pr."LastDistrictAt" >= @fresh)
        """;

    // One chunk. Every probe of a traveller runs on the already ordered stream of its outing and stops at NearbyPerPostMax, so
    // the cost per outing is bounded by constants, never by the number of users.
    internal static readonly string ChunkSql = $"""
        WITH posts AS MATERIALIZED (
          SELECT t."Id", t."OwnerUserId", t."JoinGender", t."DistrictId", t."FriendsNotifiedAt",
                 ST_SetSRID(ST_MakePoint(COALESCE(t."MeetLongitude", t."CityLongitude"), COALESCE(t."MeetLatitude", t."CityLatitude")), 4326)::geography AS g
          FROM "Trips" t
          JOIN "Users" o ON o."Id" = t."OwnerUserId" AND {SeekerActive}
          JOIN "UserProfiles" op ON op."UserId" = t."OwnerUserId" AND NOT op."IsPrivate"
            AND (t."JoinGender" = '{JoinGenders.Anyone}' OR (t."JoinGender" = '{JoinGenders.Men}' AND op."Gender" = '{SocialGenders.Male}')
                 OR (t."JoinGender" = '{JoinGenders.Women}' AND op."Gender" = '{SocialGenders.Female}'))
          WHERE t."Visibility" = '{OutingVisibilities.Public}' AND t."State" = '{OutingStates.Active}' AND t."NearbyNotifiedAt" IS NULL
            AND t."CreatedAt" < @cutoff AND t."CreatedAt" >= @stale
            AND {OutingSql.LivePublic("t")}
            AND (t."StartDate" IS NULL OR t."StartDate" <= @soon)
            AND t."MemberCount" < t."Seats"
            AND (SELECT count(*) FROM "TripJoinRequests" r WHERE r."TripId" = t."Id" AND r."Status" = '{JoinRequestStatuses.Waiting}')
                < {PostNotifyRules.PendingRequestsMax}
          ORDER BY t."CreatedAt"
          LIMIT {PostNotifyRules.NearbyPostsPerChunk}
          FOR NO KEY UPDATE OF t SKIP LOCKED),
        areas AS MATERIALIZED (
          SELECT a.id AS "Id", ST_SetSRID(ST_MakePoint(a.lng, a.lat), 4326)::geography AS c
          FROM unnest(@areaIds, @areaLng, @areaLat) AS a(id, lng, lat)),
        near AS MATERIALIZED (
          SELECT p."Id" AS trip_id, a."Id" AS district_id, ST_Distance(a.c, p.g) AS dist
          FROM posts p JOIN areas a ON a."Id" = p."DistrictId" OR ST_DWithin(a.c, p.g, {PostNotifyRules.NearbyKm * 1000})),
        cand AS (
          SELECT p."Id" AS trip_id, p."OwnerUserId" AS poster, x."UserId" AS user_id
          FROM posts p
          CROSS JOIN LATERAL (
            SELECT s."UserId"
            FROM (SELECT pr."UserId", pr."Gender", pr."GenderReviewAt", nd.dist, md5(pr."UserId"::text || p."Id"::text) AS h
                  FROM (SELECT n.district_id, n.dist FROM near n WHERE n.trip_id = p."Id") nd
                  CROSS JOIN LATERAL (
                    SELECT q."UserId", q."Gender", q."GenderReviewAt" FROM "UserProfiles" q
                    WHERE q."LastDistrictId" = nd.district_id AND q."NotifyNearbyTrips" AND q."LastDistrictAt" >= @fresh
                    ORDER BY q."LastDistrictAt" DESC
                    LIMIT {PostNotifyRules.NearbyPoolPerDistrict}) pr
                  ORDER BY nd.dist, h
                  OFFSET 0) s
            WHERE s."UserId" <> p."OwnerUserId"
              AND (p."JoinGender" = '{JoinGenders.Anyone}' OR (p."JoinGender" = '{JoinGenders.Men}' AND s."Gender" = '{SocialGenders.Male}' AND s."GenderReviewAt" IS NULL)
                   OR (p."JoinGender" = '{JoinGenders.Women}' AND s."Gender" = '{SocialGenders.Female}' AND s."GenderReviewAt" IS NULL))
              AND EXISTS (SELECT 1 FROM "Users" u WHERE u."Id" = s."UserId" AND {TravellerActive})
              AND NOT EXISTS (SELECT 1 FROM "UserBlocks" ub
                              WHERE (ub."BlockerId" = s."UserId" AND ub."BlockedId" = p."OwnerUserId")
                                 OR (ub."BlockerId" = p."OwnerUserId" AND ub."BlockedId" = s."UserId"))
              AND NOT EXISTS (SELECT 1 FROM "UserNotices" x WHERE x."UserId" = s."UserId" AND x."TripId" = p."Id"
                              AND x."Kind" = '{NoticeKinds.NearbyPosted}')
              AND NOT EXISTS (SELECT 1 FROM "UserNotices" fx WHERE fx."UserId" = s."UserId" AND fx."TripId" = p."Id"
                              AND fx."Kind" = '{NoticeKinds.FriendPosted}')
              -- a friend the friend notice job has not looked at yet is left to that job
              AND NOT (p."FriendsNotifiedAt" IS NULL AND {FriendSql.AreFriends("p.\"OwnerUserId\"", "s.\"UserId\"")})
              AND NOT EXISTS (SELECT 1 FROM "TripMembers" m WHERE m."TripId" = p."Id" AND m."UserId" = s."UserId")
              AND NOT EXISTS (SELECT 1 FROM "TripJoinRequests" r WHERE r."RequesterId" = s."UserId" AND r."TripId" = p."Id")
              AND {NearMeSql("s")}
            ORDER BY s.dist, s.h
            LIMIT {PostNotifyRules.NearbyPerPostMax}) x),
        ins AS (
          INSERT INTO "UserNotices" ("Id", "UserId", "Kind", "TripId", "ActorUserId", "RefId", "Amount", "Count", "CreatedAt", "UpdatedAt")
          SELECT gen_random_uuid(), c.user_id, '{NoticeKinds.NearbyPosted}', c.trip_id, c.poster, NULL, NULL, 1, @now, @now
          FROM cand c
          ON CONFLICT ("UserId", "Kind", "TripId") DO NOTHING
          RETURNING 1),
        done AS (
          UPDATE "Trips" t SET "NearbyNotifiedAt" = now() FROM posts p WHERE t."Id" = p."Id" RETURNING 1)
        SELECT (SELECT count(*) FROM posts)::int AS "Posts", (SELECT count(*) FROM ins)::int AS "Told"
        """;

    // After the chunks: every traveller's bell rows of this morning (the job never writes before the cutoff), so the push
    // counts all his new plans, whatever chunk or run wrote them.
    internal static readonly string ToldSql = $"""
        SELECT k."UserId", count(*)::int AS "Trips",
               (array_agg(k."TripId" ORDER BY k."TripId"))[1] AS "TripId",
               COALESCE((array_agg(a."Name" ORDER BY k."TripId"))[1], '') AS "PosterName"
        FROM "UserNotices" k LEFT JOIN "Users" a ON a."Id" = k."ActorUserId"
        WHERE k."Kind" = '{NoticeKinds.NearbyPosted}' AND k."UpdatedAt" >= @cutoff AND k."CreatedAt" >= @cutoff
        GROUP BY k."UserId"
        ORDER BY k."UserId"
        """;

    // @nearAll = everyone has the switch (Free value on, or payment off); else only an entitled Seeker row of a plan in @nearPlans.
    internal static string NearMeSql(string profile) => $"""
        (@nearAll OR EXISTS (SELECT 1 FROM "UserPlans" upl WHERE upl."UserId" = {profile}."UserId"
                             AND upl."FeatureKey" = '{PlanFeatures.Seeker}' AND {PlanRowSql.EntitledSql("upl")}
                             AND upl."PlanId" = ANY(@nearPlans)))
        """;

    internal static (bool All, Guid[] Plans) NearMeAudience(IReadOnlyList<CatalogPlan> plans, bool paymentOn)
    {
        if (SeekerLimitsService.Compute(plans, null, paymentOn, held: false).NearMe) return (true, []);
        return (false, plans.Where(p => SeekerLimitsService.Compute(plans, p.Id, paymentOn, held: false).NearMe).Select(p => p.Id).ToArray());
    }

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (!PostNotifyRules.DigestMaySend(now)) return 0;
        await plans.LoadAsync();
        var (nearAll, nearPlans) = NearMeAudience(plans.Plans ?? [], plans.PaymentOn);
        var today = IstTime.TodayIst(now);
        var cutoff = PostNotifyRules.DigestCutoffUtc(today);
        var stale = cutoff - PostNotifyRules.NearbyPendingMaxAge;
        var fresh = now - PostNotifyRules.AreaStaleAfter;
        db.Database.SetCommandTimeout(PostNotifyRules.DigestChunkTimeout);

        await db.Database.ExecuteSqlRawAsync(ExpireSql, [At("stale", stale)], ct);
        var areas = await db.Database.SqlQueryRaw<AreaRow>(AreasSql, At("fresh", fresh)).ToListAsync(ct);
        var areaIds = areas.Select(a => a.Id).ToArray();
        var areaLng = areas.Select(a => a.Lng).ToArray();
        var areaLat = areas.Select(a => a.Lat).ToArray();

        int posts = 0, bells = 0;
        for (var chunk = 0; chunk < MaxChunksPerRun; chunk++) // batch-loop: one statement per 200 outings
        {
            var row = await PgRetry.OnceAsync(db, async c => (await db.Database.SqlQueryRaw<ChunkRow>(ChunkSql,
                At("cutoff", cutoff), At("fresh", fresh), At("stale", stale), At("now", now),
                Date("soon", today.AddDays(PostNotifyRules.NearbyStartWithinDays)),
                Uuids("areaIds", areaIds), Doubles("areaLng", areaLng), Doubles("areaLat", areaLat),
                new NpgsqlParameter("nearAll", NpgsqlDbType.Boolean) { Value = nearAll }, Uuids("nearPlans", nearPlans))
                .ToListAsync(c)).First(), ct, logger);
            posts += row.Posts;
            bells += row.Told;
            if (row.Posts < PostNotifyRules.NearbyPostsPerChunk) break;
        }

        var told = await db.Database.SqlQueryRaw<ToldRow>(ToldSql, At("cutoff", cutoff)).ToListAsync(ct);
        var index = 0;
        foreach (var batch in told.Chunk(PostNotifyRules.PushBatch)) // batch-loop: one outbox statement per 1,000 travellers
            await notices.PushAsync(batch.Select(r =>
            {
                var push = SocialPushCopy.NearbyDigest(r.UserId, r.Trips, r.TripId, r.PosterName, today);
                return push with { Delay = OutingPushKeys.Paced(now, index++, told.Count) - now };
            }).ToList(), ct);
        if (told.Count > 0) notices.Wake();
        logger.LogInformation("social.nearby.digest {Posts} {Bells} {Users}", posts, bells, told.Count);
        return told.Count;
    }

    private static NpgsqlParameter Doubles(string name, double?[] values)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Double) { Value = values };

    public sealed class AreaRow
    {
        public Guid Id { get; set; }
        public double? Lng { get; set; }
        public double? Lat { get; set; }
    }

    public sealed class ChunkRow
    {
        public int Posts { get; set; }
        public int Told { get; set; }
    }

    public sealed class ToldRow
    {
        public Guid UserId { get; set; }
        public int Trips { get; set; }
        public Guid TripId { get; set; }
        public string PosterName { get; set; } = string.Empty;
    }
}
