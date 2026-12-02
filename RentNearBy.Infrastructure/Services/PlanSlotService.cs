using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Owner.Be3;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Infrastructure.Services.Outings;

// Interpolated parts are table names from the fixed Table() whitelist and catalog-typed values; every
// user-controlled value is a positional parameter.
#pragma warning disable EF1002

namespace RentNearBy.Infrastructure.Services;

// Set-based rank effects of plan changes on Stay and Taxi listings, plus the plan rows of contract 3.3 / 3.4 (rooms, photos,
// routes, special prices hidden or shown, never deleted). Bulk statements are raw SQL over a fixed table whitelist (never user
// input) with the state predicate repeated in the UPDATE.
public class PlanSlotService(
    ApplicationDbContext db, IPlanEntitlementService entitlements, IPlanCatalogCache catalog, IPaymentFeatureReader payment,
    PlanLimitsReconcile planRows, OutingLockReconcile? seekerPlans = null)
    : ILiveSlotService
{
    private sealed class DistrictRow
    {
        public Guid? DistrictId { get; set; }
    }

    private static string Table(string kind) => kind switch
    {
        ListingKinds.Stay => "\"StayListings\"",
        ListingKinds.Taxi => "\"TaxiListings\"",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown listing kind"),
    };

    public async Task LockOwnerAsync(Guid userId)
    {
        if (db.Database.CurrentTransaction == null)
            throw new InvalidOperationException("LockOwnerAsync requires an open transaction.");
        // NO KEY: child inserts that reference the user (FOR KEY SHARE) are not blocked by the plan pipeline.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Users\" WHERE \"Id\" = {userId} FOR NO KEY UPDATE");
    }

    public async Task<int> SetRankAsync(Guid userId, string kind, short rank, bool featured)
    {
        if (kind != ListingKinds.Taxi) return await SetRankAsync(userId, kind, rank, featured, 1);
        var limits = await entitlements.GetLimitsAsync(userId, kind);
        return await SetRankAsync(userId, kind, rank, featured, limits.RingWeight);
    }

    public async Task<int> SetRankAsync(Guid userId, string kind, short rank, bool featured, int ringWeight)
    {
        var t = Table(kind);
        if (kind == ListingKinds.Taxi)
        {
            var weight = (short)Math.Clamp(ringWeight, 1, 5);
            return await db.Database.ExecuteSqlRawAsync($"""
                UPDATE {t} SET "PriorityRank" = {"{1}"}, "IsFeatured" = {"{2}"}, "RingWeight" = {"{3}"}
                WHERE "UserId" = {"{0}"} AND "IsDeleted" = false
                  AND ("PriorityRank" <> {"{1}"} OR "IsFeatured" <> {"{2}"} OR "RingWeight" <> {"{3}"})
                """, userId, rank, featured, weight);
        }
        return await db.Database.ExecuteSqlRawAsync($"""
            UPDATE {t} SET "PriorityRank" = {"{1}"}, "IsFeatured" = {"{2}"}
            WHERE "UserId" = {"{0}"} AND "IsDeleted" = false
              AND ("PriorityRank" <> {"{1}"} OR "IsFeatured" <> {"{2}"})
            """, userId, rank, featured);
    }

    public async Task ApplyGrantEffectsAsync(Guid userId, string featureKey)
    {
        // Bakhli Plus has no listing effects (rank, featured, hidden rows); it unlocks plans and events up to the paid limit.
        if (featureKey == PlanFeatures.Seeker)
        {
            await SeekerPlansAsync(userId);
            return;
        }
        var limits = await entitlements.GetLimitsAsync(userId, featureKey);
        await SetRankAsync(userId, featureKey, limits.PriorityRank, limits.IsFeatured, limits.RingWeight);
        var rows = await planRows.ApplyForOwnerAsync(userId, featureKey, limits);
        if (rows.Changed && rows.HiddenAfter == 0) await planRows.ClearLimitsNoticeAsync(userId);
    }

    public async Task<ExpireEffectsResult> ExpireEffectsAsync(Guid userId, string featureKey)
    {
        // Bakhli Plus: the newest plans and events of the Free limit stay open, the rest lock; on hold or paused nothing locks.
        if (featureKey == PlanFeatures.Seeker)
            return new ExpireEffectsResult((await SeekerPlansAsync(userId)).Locked, 0, 0);
        var limits = await entitlements.GetLimitsAsync(userId, featureKey);
        var reranked = await SetRankAsync(userId, featureKey, limits.PriorityRank, limits.IsFeatured, limits.RingWeight);
        var rows = await planRows.ApplyForOwnerAsync(userId, featureKey, limits);
        await planRows.StoreLostNoticeAsync(userId, featureKey, rows);
        return new ExpireEffectsResult(Math.Max(0, rows.HiddenAfter - rows.HiddenBefore), 0, reranked);
    }

    // Inside the caller's transaction (the normal plan paths hold it with the owner lock); a caller without one gets the lazy path.
    private async Task<OutingLockResult> SeekerPlansAsync(Guid userId)
    {
        if (seekerPlans == null) return OutingLockResult.None;
        if (db.Database.CurrentTransaction != null) return await seekerPlans.ApplyAsync(userId);
        await seekerPlans.EnsureAsync(userId);
        return OutingLockResult.None;
    }

    public async Task AfterCommitAsync()
    {
        await planRows.AfterCommitAsync();
        if (seekerPlans != null) await seekerPlans.AfterCommitAsync();
    }

    public void DropAfterCommit()
    {
        planRows.DropAfterCommit();
        seekerPlans?.DropAfterCommit();
    }

    public async Task<LimitsReconcileSummary> ReconcileLimitsAsync(string kind, CancellationToken ct = default)
    {
        var result = await planRows.ReconcileAsync(kind, ct);
        return new LimitsReconcileSummary(result.Listings, result.Notified, result.DistrictIds);
    }

    // One set-based UPDATE per kind: rows whose rank/featured (and taxi ring weight) differ from the owner's current plan.
    // Plan values are inlined from the cached catalog (typed Guids/ints only, never user input). Payment OFF: ranking keys are
    // the default plan's for everyone, only an admin grant keeps its own (contract 3.1, D-24). The owner's row is the entitled one
    // of PlanRowSql (D-10).
    public async Task<RankReconcileResult> ReconcileRanksAsync(string kind)
    {
        var t = Table(kind);
        var taxi = kind == ListingKinds.Taxi;
        var snapshot = await catalog.GetAsync();
        var flag = await payment.GetAsync();
        var defaults = flag.Enabled ? snapshot.DefaultValues(kind) : PlanFeatureValues.OffValues(snapshot, kind);

        var values = new StringBuilder();
        values.Append(CultureInfo.InvariantCulture,
            $"('00000000-0000-0000-0000-000000000000'::uuid, 0, {Rank(defaults)}::smallint, {Bool(defaults.Featured)}, {Weight(defaults)}::smallint)");
        foreach (var plan in snapshot.PlansOf(kind))
            foreach (var grant in new[] { false, true })
            {
                var v = PlanFeatureValues.Effective(flag.Enabled, defaults, plan.Values, grant);
                values.Append(CultureInfo.InvariantCulture,
                    $", ('{plan.Id}'::uuid, {(grant ? 1 : 0)}, {Rank(v)}::smallint, {Bool(v.Featured)}, {Weight(v)}::smallint)");
            }
        var defRank = Rank(defaults).ToString(CultureInfo.InvariantCulture);
        var defFeatured = Bool(defaults.Featured);
        var defWeight = Weight(defaults).ToString(CultureInfo.InvariantCulture);
        var weightSet = taxi ? ", \"RingWeight\" = target.\"Weight\"" : string.Empty;
        var weightDiff = taxi ? " OR x.\"RingWeight\" <> target.\"Weight\"" : string.Empty;

        var rows = await db.Database.SqlQueryRaw<DistrictRow>($"""
            WITH pv ("PlanId", "Grant", "Rank", "Featured", "Weight") AS (VALUES {values}),
            target AS (
                SELECT l."Id",
                       COALESCE(pv."Rank", {defRank}::smallint) AS "Rank",
                       COALESCE(pv."Featured", {defFeatured}) AS "Featured",
                       COALESCE(pv."Weight", {defWeight}::smallint) AS "Weight"
                FROM {t} l
                {PlanRowSql.ActiveLateral("l.\"UserId\"", kind)}
                LEFT JOIN pv ON pv."PlanId" = up."PlanId"
                    AND pv."Grant" = CASE WHEN up."Source" = '{UserPlanSources.AdminGrant}' THEN 1 ELSE 0 END
                WHERE l."IsDeleted" = false
            )
            UPDATE {t} AS x SET "PriorityRank" = target."Rank", "IsFeatured" = target."Featured"{weightSet}
            FROM target
            WHERE x."Id" = target."Id" AND (x."PriorityRank" <> target."Rank" OR x."IsFeatured" <> target."Featured"{weightDiff})
            RETURNING x."DistrictId"
            """).ToListAsync();

        return new RankReconcileResult(
            rows.Count,
            rows.Where(r => r.DistrictId != null).Select(r => r.DistrictId!.Value).Distinct().ToList());
    }

    private static int Rank(PlanFeatureValues v) => Math.Clamp(v.Priority, 0, short.MaxValue);

    private static int Weight(PlanFeatureValues v) => Math.Clamp(v.RingWeight, 1, 5);

    private static string Bool(bool value) => value ? "true" : "false";
}
