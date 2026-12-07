using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Outings;

// Limits that can be read again after a lock was taken.
public interface IFreshSeekerLimits
{
    Task<(SeekerLimits Limits, SeekerLimits LockLimits)> FreshAsync(Guid userId, CancellationToken ct = default);

    // Batch passes drop the head of an owner they are done with.
    void Forget(Guid userId);
}

// The owner advisory lock: every create and every lock reconcile of one owner runs one after the other. Transaction-scoped.
public static class OutingOwnerLock
{
    internal const string Sql = "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))";

    public static Task TakeAsync(ApplicationDbContext db, Guid userId, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("The owner lock needs an open transaction.");
        return db.Database.ExecuteSqlRawAsync(Sql, [Text("key", OutingLockRules.OwnerLockKey(userId))], ct);
    }
}

// Create enforcement: a limit counts the owner's OPEN outings of that kind (active and not locked); joined outings never
// count. Inside the caller's transaction: owner lock, limits read after the lock, women-only needs the key, one index-only
// count. Two creates of one owner can never both pass at limit - 1: the second waits on the lock and counts the first row.
public sealed class OutingLimitGuard(ApplicationDbContext db, ISeekerLimits seekerLimits) : IOutingLimitGuard
{
    public async Task<OutingLimitRefusal?> RefusalUnderLockAsync(Guid userId, string kind, string joinGender, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("The outing limit check needs an open transaction.");
        await OutingOwnerLock.TakeAsync(db, userId, ct);
        var limits = seekerLimits is IFreshSeekerLimits fresh
            ? (await fresh.FreshAsync(userId, ct)).Limits
            : await seekerLimits.GetAsync(userId, ct);

        if (OutingGenderRule.NeedsPlus(joinGender) && !limits.GenderOnlyTrips)
            return new OutingLimitRefusal(SocialErrorTypes.PlusRequired,
                new { feature = PlusFeatures.WomenOnly, canUpgrade = limits.CanUpgrade, planState = limits.PlanState });

        var counts = await OutingLimitFacts.ReadCountsAsync(db, userId, ct);
        return Refusal(kind, limits, counts);
    }

    // used >= limit refuses. Locked rows are told, never counted.
    public static OutingLimitRefusal? Refusal(string kind, SeekerLimits limits, OwnerCounts counts)
    {
        var limit = limits.Limit(kind);
        var used = counts.Open(kind);
        if (used < limit) return null;
        return new OutingLimitRefusal(
            LimitType(kind),
            new LimitData
            {
                Kind = OutingKinds.ToWire(kind),
                Limit = limit,
                Used = used,
                Locked = counts.Locked(kind),
                FreeLimit = limits.FreeLimit(kind),
                PaidLimit = limits.PaidLimit(kind),
                CanUpgrade = limits.CanUpgrade,
                PlanState = limits.PlanState,
                EndsAt = limits.EndsAt,
            });
    }

    public static string LimitType(string kind) => kind switch
    {
        OutingKinds.Event => SocialErrorTypes.EventLimitReached,
        OutingKinds.Ride => SocialErrorTypes.RideLimitReached,
        _ => SocialErrorTypes.PlanLimitReached,
    };
}
