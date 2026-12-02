using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Outings.OutingParams;

namespace RentNearBy.Infrastructure.Services.Social;

// Owner orders 2026-11-27 (post_notify/SPEC.md 3, 5): ONE morning push at 07:00 IST that merges every new public plan or event
// near a traveller. One set-based statement (no per-user query) picks the outings that are live public (OutingSql.LivePublic:
// never a friends or private one, never locked or hidden) and were created before today's 07:00 IST (ix_trips_nearby_pending),
// re-checks them (starts within 60 days, seats left, fewer than 50 waiting requests, a public owner who fits the join gender),
// finds travellers whose last district is within 150 km (district centroid; the outing's own district always counts), applies
// the switch, the gender rule, blocks with the owner, members and requesters, keeps the 200 nearest per outing, writes one bell
// row per (traveller, outing) and marks the outings done. Then one push per traveller (key nearby:{user}:{yyyyMMdd}) in the
// same transaction, paced over 15 minutes with NextAttemptAt: a second run, a crash or a restart never sends twice.
// Outside 07:00-21:00 IST nothing is sent (catch-up). An outing still pending 7 days after creation is closed without a send.
// Owner decision 3 (2026-12-02): only travellers whose SeekerNearMe switch is on get it (SeekerLimitsService.Compute rule).
public sealed class NearbyDigestJob(
    ApplicationDbContext db, INoticeWriter notices, SeekerPlanInputs plans, TimeProvider clock, ILogger<NearbyDigestJob> logger)
    : IBuddyFeatureJob
{
    public string Name => "social-nearby-digest";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public TimeOnly? DailyAtIst => PostNotifyRules.DigestAtIst;

    private const string SeekerActive = """o."IsActive" AND o."RoleId" = """ + TravellerOnly.SeekerRoleSql;
    private const string TravellerActive = """u."IsActive" AND u."RoleId" = """ + TravellerOnly.SeekerRoleSql;

    internal static readonly string DigestSql = $"""
        WITH posts AS MATERIALIZED (
          SELECT t."Id", t."OwnerUserId", t."JoinGender", t."DistrictId",
                 ST_SetSRID(ST_MakePoint(t."CityLongitude", t."CityLatitude"), 4326)::geography AS g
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
          LIMIT {PostNotifyRules.NearbyPostsPerRun}),
        areas AS MATERIALIZED (
          SELECT d."Id", ST_Centroid(d."Boundary")::geography AS c
          FROM "Districts" d
          WHERE d."Boundary" IS NOT NULL
            AND d."Id" IN (SELECT pr."LastDistrictId" FROM "UserProfiles" pr
                           WHERE pr."NotifyNearbyTrips" AND pr."LastDistrictId" IS NOT NULL AND pr."LastDistrictAt" >= @fresh)),
        near AS (
          SELECT p."Id" AS trip_id, a."Id" AS district_id, ST_Distance(a.c, p.g) AS dist
          FROM posts p JOIN areas a ON a."Id" = p."DistrictId" OR ST_DWithin(a.c, p.g, {PostNotifyRules.NearbyKm * 1000})),
        cand AS (
          SELECT n.trip_id, p."OwnerUserId" AS poster, pr."UserId" AS user_id,
                 row_number() OVER (PARTITION BY n.trip_id ORDER BY n.dist, md5(pr."UserId"::text || n.trip_id::text)) AS rn
          FROM near n
          JOIN posts p ON p."Id" = n.trip_id
          JOIN "UserProfiles" pr ON pr."LastDistrictId" = n.district_id AND pr."NotifyNearbyTrips" AND pr."LastDistrictAt" >= @fresh
          JOIN "Users" u ON u."Id" = pr."UserId" AND {TravellerActive}
          WHERE pr."UserId" <> p."OwnerUserId"
            AND (p."JoinGender" = '{JoinGenders.Anyone}' OR (p."JoinGender" = '{JoinGenders.Men}' AND pr."Gender" = '{SocialGenders.Male}' AND pr."GenderReviewAt" IS NULL)
                 OR (p."JoinGender" = '{JoinGenders.Women}' AND pr."Gender" = '{SocialGenders.Female}' AND pr."GenderReviewAt" IS NULL))
            AND NOT EXISTS (SELECT 1 FROM "UserBlocks" ub
                            WHERE (ub."BlockerId" = pr."UserId" AND ub."BlockedId" = p."OwnerUserId")
                               OR (ub."BlockerId" = p."OwnerUserId" AND ub."BlockedId" = pr."UserId"))
            AND NOT EXISTS (SELECT 1 FROM "UserNotices" x WHERE x."UserId" = pr."UserId" AND x."TripId" = n.trip_id
                            AND x."Kind" = '{NoticeKinds.NearbyPosted}')
            AND NOT EXISTS (SELECT 1 FROM "TripMembers" m WHERE m."TripId" = n.trip_id AND m."UserId" = pr."UserId")
            AND NOT EXISTS (SELECT 1 FROM "TripJoinRequests" r WHERE r."TripId" = n.trip_id AND r."RequesterId" = pr."UserId")
            AND {NearMeSql("pr")}),
        ins AS (
          INSERT INTO "UserNotices" ("Id", "UserId", "Kind", "TripId", "ActorUserId", "RefId", "Amount", "Count", "CreatedAt", "UpdatedAt")
          SELECT gen_random_uuid(), c.user_id, '{NoticeKinds.NearbyPosted}', c.trip_id, c.poster, NULL, NULL, 1, now(), now()
          FROM cand c WHERE c.rn <= {PostNotifyRules.NearbyPerPostMax}
          ON CONFLICT ("UserId", "Kind", "TripId") DO NOTHING
          RETURNING "UserId", "TripId", "ActorUserId"),
        done AS (
          UPDATE "Trips" t SET "NearbyNotifiedAt" = now() FROM posts p WHERE t."Id" = p."Id" RETURNING t."Id"),
        expired AS (
          UPDATE "Trips" t SET "NearbyNotifiedAt" = now()
          WHERE t."Visibility" = '{OutingVisibilities.Public}' AND t."State" = '{OutingStates.Active}'
            AND t."NearbyNotifiedAt" IS NULL AND t."CreatedAt" < @stale RETURNING t."Id")
        SELECT k."UserId", count(*)::int AS "Trips",
               (array_agg(k."TripId" ORDER BY k."TripId"))[1] AS "TripId",
               COALESCE((array_agg(a."Name" ORDER BY k."TripId"))[1], '') AS "PosterName"
        FROM ins k LEFT JOIN "Users" a ON a."Id" = k."ActorUserId"
        GROUP BY k."UserId"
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
        // One set-based statement over every pending outing: give it more than the 30 s default so a big morning never fails and
        // rolls over to the next day (a failed run marks the day done in the job runner).
        db.Database.SetCommandTimeout(PostNotifyRules.DigestCommandTimeout);
        var told = await PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var rows = await db.Database.SqlQueryRaw<ToldRow>(DigestSql,
                At("cutoff", cutoff), At("fresh", now - PostNotifyRules.AreaStaleAfter),
                At("stale", cutoff - PostNotifyRules.NearbyPendingMaxAge),
                Date("soon", today.AddDays(PostNotifyRules.NearbyStartWithinDays)),
                new NpgsqlParameter("nearAll", NpgsqlDbType.Boolean) { Value = nearAll }, Uuids("nearPlans", nearPlans)).ToListAsync(c);
            var index = 0;
            foreach (var chunk in rows.Chunk(PostNotifyRules.PushBatch)) // batch-loop: one outbox statement per 1,000 travellers
                await notices.PushAsync(chunk.Select(r =>
                {
                    var push = SocialPushCopy.NearbyDigest(r.UserId, r.Trips, r.TripId, r.PosterName, today);
                    return push with { Delay = OutingPushKeys.Paced(now, index++, rows.Count) - now };
                }).ToList(), c);
            await tx.CommitAsync(c);
            return rows.Count;
        }, ct, logger);
        if (told > 0) notices.Wake();
        logger.LogInformation("social.nearby.digest {Users}", told);
        return told;
    }

    public sealed class ToldRow
    {
        public Guid UserId { get; set; }
        public int Trips { get; set; }
        public Guid TripId { get; set; }
        public string PosterName { get; set; } = string.Empty;
    }
}
