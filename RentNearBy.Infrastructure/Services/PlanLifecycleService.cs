using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Owner;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Infrastructure.Services;

// Every 5 minutes (first run at startup), one scope per unit of work:
//   1. Expiry: each due Active plan is claimed with a conditional UPDATE ... RETURNING inside its own
//      transaction under the owner lock, then its listing effects run (ranks back to free) and a PlanExpired inbox row is written. A renew that moved EndsAt first wins (0 rows).
//   2. Reminder: one claim of ReminderSentAt per plan (7 days ahead, half the term for short plans).
//   3. Daily (or at once on the payment switch): set-based rank reconcile per kind (drift repair), then the plan limits
//      reconcile (rows hidden or shown by plan, contract 3.4), then every Seeker's plan and event locks (batched).
//   4. Outing lock sweep, every tick: seekers whose plan row changed since the last tick and a keyset slice of the owners
//      that hold a lock (2,000 per tick); each is reconciled only on drift. The cursor lives in this process: a restart
//      begins again from the first owner, which is safe because the reconcile is idempotent.
// Pushes go to notification.push after commit; caches are busted once per batch and kind.
// Play-owned rows (PlaySubscriptionId set) are expired by the Play sync, not by this clock. Two safety nets
// only: 72 h past EndsAt with Google unreachable (one sync first, claim only on ApiError), or a subscription
// that is no longer Mapped (claimed at once). A Replaced subscription waits for its successor's sync and only
// falls under the 72 h net. Reminders for Play rows go out only once auto-renew is off.
public class PlanLifecycleService(IServiceScopeFactory scopeFactory, IRabbitMqPublisher publisher, ILogger<PlanLifecycleService> logger)
    : BackgroundService
{
    // D-12 / FB-39: the expiry pass every 5 minutes (one indexed read when nothing is due), the reminder pass hourly, and the
    // daily limits and rank reconcile on the first tick of each IST day (right after 00:00 IST, FB-18) or at once on the switch.
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan ReminderEvery = TimeSpan.FromHours(1);
    private const int Batch = 500;

    private const string SweepBeat = "outing.lock.sweep";
    // Plan rows changed up to this long before the last tick are looked at again (clock skew, a commit that landed late).
    private static readonly TimeSpan SweepOverlap = TimeSpan.FromMinutes(2);

    private DateOnly? _lastReconcileDay;
    private DateTime _lastReminder = DateTime.MinValue;
    private Guid _sweepAfter = Guid.Empty;
    private DateTime? _lastSweep;

    // The reconcile runs when the IST day of now differs from the day of the last run (null = never ran, or the switch asked).
    internal static bool ReconcileDue(DateOnly? lastReconcileDay, DateTime nowUtc) => lastReconcileDay != IstTime.TodayIst(nowUtc);

    private sealed class DuePlan
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string FeatureKey { get; set; } = string.Empty;
        public Guid PlanId { get; set; }
        public DateTime EndsAt { get; set; }
        public Guid? PlaySubscriptionId { get; set; }
        public string? MappingStatus { get; set; }
        public string? PurchaseToken { get; set; }
    }

    private sealed class RemindPlan
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string FeatureKey { get; set; } = string.Empty;
        public Guid PlanId { get; set; }
        public DateTime EndsAt { get; set; }
        public Guid? PlaySubscriptionId { get; set; }
    }

    private enum PlayClaim { None, Stale, Detached }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Hourly, or at once when the payment switch flips (IPlanReconcileSignal, contract 3.4): then the limits reconcile runs now.
        IPlanReconcileSignal? signal;
        using (var scope = scopeFactory.CreateScope()) signal = scope.ServiceProvider.GetService<IPlanReconcileSignal>();
        DateTime next;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunOnceAsync(stoppingToken);
                next = DateTime.UtcNow + Interval;
                while (!stoppingToken.IsCancellationRequested)
                {
                    var wait = next - DateTime.UtcNow;
                    if (wait <= TimeSpan.Zero) break;
                    var requested = signal != null
                        ? await signal.WaitAsync(wait, stoppingToken)
                        : await DelayAsync(wait, stoppingToken);
                    if (!requested) continue;
                    _lastReconcileDay = null;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<bool> DelayAsync(TimeSpan wait, CancellationToken ct)
    {
        await Task.Delay(wait, ct);
        return false;
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            var expired = await ExpirePassAsync(ct);
            var reminded = 0;
            if (DateTime.UtcNow - _lastReminder >= ReminderEvery)
            {
                reminded = await ReminderPassAsync(ct);
                _lastReminder = DateTime.UtcNow;
            }
            if (expired + reminded > 0)
                logger.LogInformation("Plan lifecycle: expired={Expired} reminded={Reminded}", expired, reminded);

            var now = DateTime.UtcNow;
            if (ReconcileDue(_lastReconcileDay, now))
            {
                await ReconcilePassAsync();
                await OutingLockPassAsync(ct);
                _lastReconcileDay = IstTime.TodayIst(now);
            }
            await OutingLockSweepAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Plan lifecycle run failed");
        }
    }

    // ---------------------------------------------------------------- pass 1: expiry

    // Keyset scan on (EndsAt, Id): every due row is visited once per run, claimed or not, so rows that stay
    // Active (a stuck Play row) never hide the rows behind them. A Mapped Play row that Google answered in the
    // last 24 h is not re-synced here (the reconciler keeps syncing it); an ApiError leaves LastSyncError set.
    private const string DueSelect = """
        SELECT up."Id", up."UserId", up."FeatureKey", up."PlanId", up."EndsAt", up."PlaySubscriptionId",
               ps."MappingStatus", ps."PurchaseToken"
        FROM "UserPlans" up
        LEFT JOIN "PlaySubscriptions" ps ON ps."Id" = up."PlaySubscriptionId"
        WHERE up."Status" = 'Active' AND (
            (up."PlaySubscriptionId" IS NULL AND up."EndsAt" <= now())
            OR (up."PlaySubscriptionId" IS NOT NULL AND (
                (up."EndsAt" <= now() - interval '72 hours'
                    AND NOT (ps."MappingStatus" = 'Mapped' AND ps."LastSyncError" IS NULL
                             AND ps."LastSyncedAt" >= now() - interval '24 hours'))
                OR (ps."MappingStatus" <> 'Mapped' AND ps."DetachedReason" IS DISTINCT FROM 'Replaced'))))
        """;

    private async Task<int> ExpirePassAsync(CancellationToken ct)
    {
        var total = 0;
        DateTime? afterEndsAt = null;
        var afterId = Guid.Empty;
        while (!ct.IsCancellationRequested)
        {
            List<DuePlan> due;
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                due = afterEndsAt is { } at
                    ? await db.Database.SqlQueryRaw<DuePlan>(DueSelect + """
                         AND (up."EndsAt", up."Id") > ({1}, {2})
                        ORDER BY up."EndsAt", up."Id"
                        LIMIT {0}
                        """, Batch, at, afterId).ToListAsync(ct)
                    : await db.Database.SqlQueryRaw<DuePlan>(DueSelect + """

                        ORDER BY up."EndsAt", up."Id"
                        LIMIT {0}
                        """, Batch).ToListAsync(ct);
            }
            if (due.Count == 0) break;
            afterEndsAt = due[^1].EndsAt;
            afterId = due[^1].Id;

            var expiredUsers = new Dictionary<string, HashSet<Guid>>();
            try
            {
                foreach (var plan in due)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await ExpireOneAsync(plan))
                    {
                        total++;
                        if (!expiredUsers.TryGetValue(plan.FeatureKey, out var users))
                            expiredUsers[plan.FeatureKey] = users = [];
                        users.Add(plan.UserId);
                    }
                }
            }
            finally
            {
                await BustBatchAsync(expiredUsers);
            }
            if (due.Count < Batch) break;
        }
        return total;
    }

    private async Task<bool> ExpireOneAsync(DuePlan plan)
    {
        NotificationEvent? notification = null;
        try
        {
            var playClaim = PlayClaim.None;
            if (plan.PlaySubscriptionId != null)
            {
                playClaim = await DecidePlayClaimAsync(plan);
                if (playClaim == PlayClaim.None) return false;
            }

            using var scope = scopeFactory.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<ApplicationDbContext>();
            var slots = sp.GetRequiredService<ILiveSlotService>();
            var catalog = sp.GetRequiredService<IPlanCatalogCache>();

            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                await slots.LockOwnerAsync(plan.UserId);
                var claimed = playClaim switch
                {
                    PlayClaim.Stale => await db.Database.SqlQueryRaw<Guid>("""
                        UPDATE "UserPlans" SET "Status" = 'Expired', "UpdatedAt" = now()
                        WHERE "Id" = {0} AND "Status" = 'Active' AND "PlaySubscriptionId" = {1}
                          AND "EndsAt" <= now() - interval '72 hours'
                        RETURNING "Id" AS "Value"
                        """, plan.Id, plan.PlaySubscriptionId.Value).ToListAsync(),
                    PlayClaim.Detached => await db.Database.SqlQueryRaw<Guid>("""
                        UPDATE "UserPlans" up SET "Status" = 'Expired', "UpdatedAt" = now()
                        WHERE up."Id" = {0} AND up."Status" = 'Active' AND up."PlaySubscriptionId" = {1}
                          AND EXISTS (SELECT 1 FROM "PlaySubscriptions" ps
                                      WHERE ps."Id" = up."PlaySubscriptionId" AND ps."MappingStatus" <> 'Mapped')
                        RETURNING up."Id" AS "Value"
                        """, plan.Id, plan.PlaySubscriptionId.Value).ToListAsync(),
                    _ => await db.Database.SqlQueryRaw<Guid>("""
                        UPDATE "UserPlans" SET "Status" = 'Expired', "UpdatedAt" = now()
                        WHERE "Id" = {0} AND "Status" = 'Active' AND "EndsAt" <= now() AND "PlaySubscriptionId" IS NULL
                        RETURNING "Id" AS "Value"
                        """, plan.Id).ToListAsync(),
                };
                if (claimed.Count == 0)
                {
                    await tx.RollbackAsync();
                    slots.DropAfterCommit();
                    return false;
                }

                var effects = await slots.ExpireEffectsAsync(plan.UserId, plan.FeatureKey);
                var planName = (await catalog.GetAsync()).GetPlan(plan.PlanId)?.Name ?? "Your plan";
                notification = playClaim == PlayClaim.None
                    ? PlanNotifications.Expired(plan.UserId, plan.FeatureKey, planName)
                    : PlanNotifications.Ended(plan.UserId, plan.FeatureKey, planName, refunded: false);
                await PlanNotifications.ForSeekerEndAsync(db, notification, plan.FeatureKey, plan.UserId);
                db.NotificationEvents.Add(notification);
                await db.SaveChangesAsync();
                await tx.CommitAsync();

                if (playClaim == PlayClaim.Stale)
                    logger.LogWarning(PlaySyncLogEvents.SweepStaleExpiry,
                        "Play plan {UserPlanId} of user {UserId} expired 72 h past EndsAt with Google unreachable", plan.Id, plan.UserId);
                else if (playClaim == PlayClaim.Detached)
                    logger.LogWarning(PlaySyncLogEvents.SweepDetachedExpiry,
                        "Play plan {UserPlanId} of user {UserId} expired: subscription {SubscriptionId} is {Status}",
                        plan.Id, plan.UserId, plan.PlaySubscriptionId, plan.MappingStatus);
                logger.LogInformation(
                    "Plan {UserPlanId} of user {UserId} expired ({Kind}): paused={Paused} reranked={Reranked}",
                    plan.Id, plan.UserId, plan.FeatureKey, effects.Paused, effects.Reranked);
            }

            await slots.AfterCommitAsync();
            await PlanNotifications.PublishAsync(publisher, notification, logger);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Plan expiry failed for {UserPlanId}; retried next run", plan.Id);
            return false;
        }
    }

    // Net (a): one sync first; only an unreachable Google (ApiError) lets the clock expire the row. Net (b):
    // the subscription is no longer Mapped (also after a sync that just detached or rejected it).
    private async Task<PlayClaim> DecidePlayClaimAsync(DuePlan plan)
    {
        if (plan.MappingStatus != PlayMappingStatuses.Mapped) return PlayClaim.Detached;

        using var scope = scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        PlaySyncOutcome outcome;
        try
        {
            outcome = (await sp.GetRequiredService<IPlayBillingSyncService>()
                .SyncTokenAsync(new PlaySyncRequest(plan.PurchaseToken!, PurchaseSources.PlayReconcile))).Outcome;
        }
        catch (PlanServiceException)
        {
            outcome = PlaySyncOutcome.ApiError;
        }
        if (outcome == PlaySyncOutcome.ApiError) return PlayClaim.Stale;

        var status = await sp.GetRequiredService<ApplicationDbContext>().PlaySubscriptions.AsNoTracking()
            .Where(s => s.Id == plan.PlaySubscriptionId)
            .Select(s => s.MappingStatus)
            .FirstOrDefaultAsync();
        return status is null or PlayMappingStatuses.Mapped ? PlayClaim.None : PlayClaim.Detached;
    }

    // One DISTINCT district query and one bust per kind for the whole batch.
    private async Task BustBatchAsync(Dictionary<string, HashSet<Guid>> expiredUsers)
    {
        if (expiredUsers.Count == 0) return;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var invalidator = scope.ServiceProvider.GetRequiredService<IListingCacheInvalidator>();
            foreach (var (kind, users) in expiredUsers)
                await invalidator.BustForUsersAsync(users, kind);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plan expiry cache bust failed");
        }
    }

    // ---------------------------------------------------------------- pass 2: reminder

    private async Task<int> ReminderPassAsync(CancellationToken ct)
    {
        var total = 0;
        while (!ct.IsCancellationRequested)
        {
            var notifications = new List<NotificationEvent>();
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var snapshot = await scope.ServiceProvider.GetRequiredService<IPlanCatalogCache>().GetAsync();

                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var claimed = await db.Database.SqlQueryRaw<RemindPlan>("""
                    UPDATE "UserPlans" SET "ReminderSentAt" = now()
                    WHERE "Id" IN (
                        SELECT "Id" FROM "UserPlans"
                        WHERE "Status" = 'Active' AND "ReminderSentAt" IS NULL
                          AND "EndsAt" > now() AND "EndsAt" <= now() + interval '7 days'
                          AND "EndsAt" <= now() + LEAST(interval '7 days', ("EndsAt" - "StartsAt") / 2)
                          AND ("PlaySubscriptionId" IS NULL OR "PlayAutoRenewEnabled" = false)
                        LIMIT {0})
                      AND "Status" = 'Active' AND "ReminderSentAt" IS NULL AND "EndsAt" > now()
                      AND ("PlaySubscriptionId" IS NULL OR "PlayAutoRenewEnabled" = false)
                    RETURNING "Id", "UserId", "FeatureKey", "PlanId", "EndsAt", "PlaySubscriptionId"
                    """, Batch).ToListAsync(ct);
                if (claimed.Count == 0)
                {
                    await tx.RollbackAsync(ct);
                    break;
                }

                foreach (var p in claimed)
                {
                    var name = snapshot.GetPlan(p.PlanId)?.Name ?? "Your plan";
                    var n = p.PlaySubscriptionId == null
                        ? PlanNotifications.Expiring(p.UserId, p.FeatureKey, name, p.EndsAt)
                        : PlanNotifications.ExpiringCancelled(p.UserId, p.FeatureKey, name, p.EndsAt);
                    if (p.FeatureKey == PlanFeatures.Seeker)
                        n.Body += SeekerPlanCopy.WillLock(await SeekerWillLockAsync(db, snapshot, p.UserId, ct));
                    db.NotificationEvents.Add(n);
                    notifications.Add(n);
                }
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                total += claimed.Count;

                foreach (var n in notifications)
                    await PlanNotifications.PublishAsync(publisher, n, logger);
                if (claimed.Count < Batch) break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Plan reminder batch failed; retried next run");
                break;
            }
        }
        return total;
    }

    // Open plans and events above the Free limits: what the end of Plus would lock.
    private static async Task<int> SeekerWillLockAsync(ApplicationDbContext db, PlanCatalogSnapshot snapshot, Guid userId, CancellationToken ct)
    {
        var counts = await OutingLimitFacts.ReadCountsAsync(db, userId, ct);
        var free = snapshot.DefaultPlan(PlanFeatures.Seeker)?.Features;
        int Free(string key) => free != null && free.TryGetValue(key, out var v) ? v : SeekerPlanKeys.FreeDefault(key);
        return Math.Max(0, counts.OpenPlans - Free(SeekerPlanKeys.Plans)) + Math.Max(0, counts.OpenEvents - Free(SeekerPlanKeys.Events));
    }

    // ---------------------------------------------------------------- pass 4: outing locks

    // Daily and on the payment switch: every Seeker with outings, 200 owners per batch with a pause.
    private async Task OutingLockPassAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService<OutingLockReconcile>() is { } reconcile) await reconcile.ReconcileAllAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Outing lock reconcile failed; the sweep repairs what is left");
        }
    }

    private async Task OutingLockSweepAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var sp = scope.ServiceProvider;
            if (sp.GetService<OutingLockReconcile>() is not { } reconcile) return;
            var started = DateTime.UtcNow;
            var since = SweepSince(_lastSweep, started);
            var (next, _) = await reconcile.SweepAsync(_sweepAfter, since, OutingLockRules.SweepOwnersPerTick, ct);
            _sweepAfter = next;
            _lastSweep = started;
            sp.GetService<WorkerHeartbeats>()?.Beat(SweepBeat);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Outing lock sweep failed; retried next tick");
        }
    }

    // First tick after a start: one day back, so a crash between a plan commit and its effects is found.
    internal static DateTime SweepSince(DateTime? lastSweep, DateTime nowUtc)
        => (lastSweep ?? nowUtc.AddDays(-1)) - SweepOverlap;

    // ---------------------------------------------------------------- pass 3: rank reconcile

    private async Task ReconcilePassAsync()
    {
        foreach (var kind in PlanFeatures.All)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var slots = scope.ServiceProvider.GetRequiredService<ILiveSlotService>();
                var invalidator = scope.ServiceProvider.GetRequiredService<IListingCacheInvalidator>();
                var result = await slots.ReconcileRanksAsync(kind);
                if (result.Rows > 0)
                {
                    logger.LogWarning("Rank reconcile fixed {Rows} {Kind} rows (drift)", result.Rows, kind);
                    await invalidator.BustDistrictsAsync(kind, result.DistrictIds);
                }
                var limits = await slots.ReconcileLimitsAsync(kind);
                if (limits.Listings > 0)
                {
                    logger.LogInformation("Plan limits reconcile changed {Listings} {Kind} listings, notified {Notified}", limits.Listings, kind, limits.Notified);
                    await invalidator.BustDistrictsAsync(kind, limits.DistrictIds);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Rank reconcile failed for {Kind}", kind);
            }
        }
    }
}
