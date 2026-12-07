using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Outings;

// The ONLY writer of Trips.LockedAt (ARCHITECTURE 7): what the Seeker plan does to the owner's plans and events when Plus
// ends and when it comes back. One idempotent function (OutingLockChoice); run by the plan pipeline inside its transaction
// under the Users lock (PlanSlotService grant and expiry effects), on drift from GET /social/me, after an admin plan edit or
// the payment switch (ReconcileAllAsync) and by the keyset sweep. Kept, never deleted; deleting or completing never unlocks.
public sealed class OutingLockReconcile(
    ApplicationDbContext db, ISeekerLimits seekerLimits, IBuddyLiveHints hints, INoticeWriter notices,
    ILogger<OutingLockReconcile> logger, ISocialRealtime? realtime = null) : IOutingLockReconcile
{
    private readonly HashSet<Guid> _owners = [];
    private readonly HashSet<Guid> _requesters = [];
    private readonly HashSet<Guid> _trips = [];
    private readonly HashSet<Guid> _lockedTrips = [];
    private readonly HashSet<Guid> _unlockedTrips = [];

    private sealed class RowSql
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public bool WomenOnly { get; set; }
        public bool Locked { get; set; }
        public bool Active { get; set; }
    }

    // Index-only: ix_trips_owner_active for the active rows, ix_trips_locked_owner for a lock left on a finished row.
    internal static readonly string RowsSql = $"""
        SELECT t."Id", t."Kind", t."CreatedAt",
               (t."JoinGender" = '{JoinGenders.Women}') AS "WomenOnly",
               (t."LockedAt" IS NOT NULL) AS "Locked",
               {OutingSql.Active("t")} AS "Active"
        FROM "Trips" t
        WHERE t."OwnerUserId" = @me AND ({OutingSql.Active("t")} OR t."LockedAt" IS NOT NULL)
        """;

    // ONE statement for every change: @lock rows get the lock time, @unlock and @stale rows lose it.
    internal const string ApplySql = """
        UPDATE "Trips" SET "LockedAt" = CASE WHEN "Id" = ANY(@lock) THEN now() ELSE NULL END, "UpdatedAt" = now()
        WHERE "OwnerUserId" = @me
          AND (("Id" = ANY(@lock) AND "LockedAt" IS NULL) OR ("Id" = ANY(@clear) AND "LockedAt" IS NOT NULL))
        """;

    // Waiting requests of the newly locked outings are closed and their owner notices go; members stay. They do not come back.
    internal static readonly string CloseRequestsSql = $"""
        WITH r AS (
          UPDATE "TripJoinRequests" SET "Status" = '{JoinRequestStatuses.Closed}', "EndedAt" = now()
          WHERE "TripId" = ANY(@ids) AND "Status" = '{JoinRequestStatuses.Waiting}'
          RETURNING "Id", "RequesterId"),
        n AS (DELETE FROM "UserNotices" WHERE "Kind" = '{NoticeKinds.JoinRequest}' AND "TripId" IN (SELECT "Id" FROM r))
        SELECT r."RequesterId" AS "Value" FROM r
        """;

    internal static readonly string LockOwnerSql = $"""
        SELECT 1 FROM "Users" WHERE "Id" = @me {OutingSql.RowLock}
        """;

    // The drift repair never queues behind the plan pipeline: one second, then this call skips it.
    internal const string LockTimeoutSql = "SET LOCAL lock_timeout = '1s'";

    // Owners a Seeker plan value or the payment switch can move: an active outing or a lock. Keyset on the owner id.
    internal static readonly string AffectedOwnersSql = $"""
        SELECT x."Value" FROM (
          SELECT DISTINCT t."OwnerUserId" AS "Value" FROM "Trips" t
          JOIN "Users" u ON u."Id" = t."OwnerUserId" AND u."RoleId" = {TravellerOnly.SeekerRoleSql}
          WHERE t."OwnerUserId" > @after AND (t."State" = '{OutingStates.Active}' OR t."LockedAt" IS NOT NULL)
        ) x ORDER BY x."Value" LIMIT @take
        """;

    // Sweep candidates, never a full scan of Trips: owners that hold a lock (ix_trips_locked_owner, keyset) ...
    internal const string LockedOwnersSql = """
        SELECT x."Value" FROM (
          SELECT DISTINCT t."OwnerUserId" AS "Value" FROM "Trips" t
          WHERE t."LockedAt" IS NOT NULL AND t."OwnerUserId" > @after
        ) x ORDER BY x."Value" LIMIT @take
        """;

    // ... and seekers whose plan row changed since the last tick (ix_userplans_updated).
    internal static readonly string ChangedPlanOwnersSql = $"""
        SELECT DISTINCT up."UserId" AS "Value" FROM "UserPlans" up
        WHERE up."UpdatedAt" >= @since AND up."FeatureKey" = '{PlanFeatures.Seeker}'
        LIMIT @take
        """;

    // Caller holds a transaction and the owner's Users row lock (plan grant, expiry, refund, revoke, carry-over).
    // The ONE lock order of the plan pipeline and of the drift repair: Users row -> owner advisory lock -> Trips rows.
    // Owner "complete" and the completion sweep hold a Trips row and write Users last (TripCompletionCounter): where the two
    // cross, the drift repair gives way (EnsureChangedAsync skips) and complete is the side that retries (PgRetry.OnceAsync).
    public async Task<OutingLockResult> ApplyAsync(Guid userId, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("The outing lock reconcile needs an open transaction.");
        await OutingOwnerLock.TakeAsync(db, userId, ct);
        var (targets, stale) = await ChooseAsync(userId, fresh: true, ct);
        var result = new OutingLockResult(targets.Lock.Count, targets.Unlock.Count, targets.LockedPlans, targets.LockedEvents, targets.LockedRides);
        if (!targets.Changed && stale.Count == 0) return result;

        var toLock = targets.Lock.OrderBy(id => id).ToList();
        var toClear = targets.Unlock.Concat(stale).OrderBy(id => id).ToList();
        await db.Database.ExecuteSqlRawAsync(ApplySql, [Uuid("me", userId), Uuids("lock", toLock), Uuids("clear", toClear)], ct);
        if (toLock.Count > 0)
        {
            var requesters = await db.Database.SqlQueryRaw<Guid>(CloseRequestsSql, Uuids("ids", toLock)).ToListAsync(ct);
            foreach (var r in requesters) _requesters.Add(r);
        }

        var locked = targets.LockedPlans + targets.LockedEvents + targets.LockedRides;
        if (locked > 0)
            await notices.UpsertAsync([new NoticeUpsert(userId, NoticeKinds.PlanLimitsChanged, NoticeKinds.NoTrip, null, null, locked)], ct);
        else
            await notices.DeleteAsync(NoticeKinds.PlanLimitsChanged, NoticeKinds.NoTrip, [userId], ct);

        _owners.Add(userId);
        foreach (var id in toLock) { _trips.Add(id); _lockedTrips.Add(id); _unlockedTrips.Remove(id); }
        foreach (var id in targets.Unlock) { _trips.Add(id); _unlockedTrips.Add(id); _lockedTrips.Remove(id); }
        logger.LogInformation("outing.lock.reconciled {UserId} locked {Locked} unlocked {Unlocked} left {LockedPlans}/{LockedEvents}/{LockedRides}",
            userId, targets.Lock.Count, targets.Unlock.Count, targets.LockedPlans, targets.LockedEvents, targets.LockedRides);
        return result;
    }

    // The two states the drift repair gives way to: a lock wait past lock_timeout and a deadlock. Null = a real failure.
    internal static string? LockSkipState(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected } pg)
                return pg.SqlState;
        return null;
    }

    public async Task EnsureAsync(Guid userId, CancellationToken ct = default) => await EnsureChangedAsync(userId, ct);

    // A read without a change takes no lock; a drift is fixed under the Users lock, waiting at most lock_timeout for it.
    // Never throws: a held row (55P03), a deadlock with "complete" (40P01) or any failure leaves the rows to the next read,
    // plan event or sweep. True = rows were written.
    public async Task<bool> EnsureChangedAsync(Guid userId, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction != null) return false;
        OutingLockResult result;
        try
        {
            var (targets, stale) = await ChooseAsync(userId, fresh: false, ct);
            if (!targets.Changed && stale.Count == 0) return false;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync(LockTimeoutSql, ct);
            await db.Database.ExecuteSqlRawAsync(LockOwnerSql, [Uuid("me", userId)], ct);
            result = await ApplyAsync(userId, ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (LockSkipState(ex) is { } state)
        {
            DropAfterCommit();
            logger.LogInformation("outing.lock.ensure skipped for {UserId} ({SqlState}); the next read or sweep repairs it", userId, state);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DropAfterCommit();
            logger.LogWarning(ex, "outing.lock.ensure failed for {UserId}; retried on the next read or sweep", userId);
            return false;
        }
        await AfterCommitAsync();
        return result.Changed;
    }

    // After an admin edit of a Seeker plan or the payment switch (values come from the refreshed catalog): every affected
    // owner, 200 per batch with a pause, so the pass never holds the pool. Each owner costs two reads; a lock only on drift.
    public async Task ReconcileAllAsync(CancellationToken ct = default)
    {
        var after = Guid.Empty;
        var changed = 0;
        var seen = 0;
        while (!ct.IsCancellationRequested)
        {
            var owners = await OwnersAsync(AffectedOwnersSql, after, OutingLockRules.ReconcileBatch, ct);
            if (owners.Count == 0) break;
            foreach (var owner in owners) // batch-loop: two cheap reads per owner, a lock only on drift
            {
                if (await EnsureChangedAsync(owner, ct)) changed++;
                Forget(owner);
            }
            seen += owners.Count;
            after = owners[^1];
            if (owners.Count < OutingLockRules.ReconcileBatch) break;
            await Task.Delay(OutingLockRules.ReconcilePause, ct);
        }
        logger.LogInformation("outing.lock.reconcile_all owners {Owners} changed {Changed}", seen, changed);
    }

    // One sweep tick: seekers whose plan row changed since `since`, then up to `take` lock holders after the cursor.
    // Returns the next cursor (Guid.Empty = the keyset wrapped) and the owners it repaired.
    public async Task<(Guid Next, int Repaired)> SweepAsync(Guid after, DateTime since, int take, CancellationToken ct = default)
    {
        var recent = await db.Database.SqlQueryRaw<Guid>(ChangedPlanOwnersSql, At("since", since), Int("take", take)).ToListAsync(ct);
        var holders = await OwnersAsync(LockedOwnersSql, after, take, ct);
        var repaired = 0;
        foreach (var owner in recent.Concat(holders).Distinct()) // batch-loop: two cheap reads per owner, a lock only on drift
        {
            if (ct.IsCancellationRequested) break;
            if (await EnsureChangedAsync(owner, ct)) repaired++;
            Forget(owner);
        }
        if (repaired > 0) logger.LogWarning("outing.lock.drift {Count}", repaired);
        return (holders.Count < take ? Guid.Empty : holders[^1], repaired);
    }

    private Task<List<Guid>> OwnersAsync(string sql, Guid after, int take, CancellationToken ct)
        => db.Database.SqlQueryRaw<Guid>(sql, Uuid("after", after), Int("take", take)).ToListAsync(ct);

    private void Forget(Guid userId)
    {
        if (seekerLimits is IFreshSeekerLimits fresh) fresh.Forget(userId);
    }

    private async Task<(OutingLockTargets Targets, List<Guid> Stale)> ChooseAsync(Guid userId, bool fresh, CancellationToken ct)
    {
        var limits = fresh && seekerLimits is IFreshSeekerLimits f
            ? (await f.FreshAsync(userId, ct)).LockLimits
            : await seekerLimits.GetLockLimitsAsync(userId, ct);
        var rows = await db.Database.SqlQueryRaw<RowSql>(RowsSql, Uuid("me", userId)).ToListAsync(ct);
        var active = rows.Where(r => r.Active)
            .Select(r => new OutingLockRow(r.Id, r.Kind, r.CreatedAt, r.WomenOnly, r.Locked)).ToList();
        var targets = OutingLockChoice.Choose(
            active.Where(r => !r.Locked).ToList(), active.Where(r => r.Locked).ToList(),
            limits.Plans, limits.Events, limits.GenderOnlyTrips, OutingLockRules.Entitled(limits.PlanState), limits.Rides);
        return (targets, rows.Where(r => !r.Active && r.Locked).Select(r => r.Id).ToList());
    }

    // After the caller's commit: the owner's limits and lists change, the open pages of the moved outings refresh, waiting
    // requesters see their request closed. Never throws.
    public async Task AfterCommitAsync()
    {
        var owners = _owners.ToList();
        var requesters = _requesters.ToList();
        var trips = _trips.ToList();
        var lockedTrips = _lockedTrips.ToList();
        var unlockedTrips = _unlockedTrips.ToList();
        DropAfterCommit();
        if (owners.Count == 0) return;
        try
        {
            await hints.PlanChangedAsync(null, OutingLive.Limits, owners);
            await hints.SocialChangedAsync(SocialLiveScopes.JoinRequests, owners);
            if (requesters.Count > 0) await hints.SocialChangedAsync(SocialLiveScopes.MyJoinRequests, requesters);
            foreach (var trip in trips) await hints.PlanWatchersAsync(trip, OutingLive.Page);
            if (realtime is not null) await TripGroupChat.SendLockHintsAsync(db, realtime, lockedTrips, unlockedTrips);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "outing.lock.after_commit failed");
        }
    }

    public void DropAfterCommit()
    {
        _owners.Clear();
        _requesters.Clear();
        _trips.Clear();
        _lockedTrips.Clear();
        _unlockedTrips.Clear();
    }
}
