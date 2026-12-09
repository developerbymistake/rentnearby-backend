using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Outings;

// The two reads every limit, usage and lock decision is made from. Statement 1 = the head (user, hold, entitlement inputs,
// profile) in ONE SQL; statement 2 = the owner's counts, index-only over ix_trips_owner_active plus the requester's Waiting rows.
public sealed class OutingLimitFacts(ApplicationDbContext db, SeekerPlanInputs inputs, TimeProvider clock) : IOutingLimitFacts
{
    private sealed class CountsRow
    {
        public int OpenPlans { get; set; }
        public int LockedPlans { get; set; }
        public int OpenEvents { get; set; }
        public int LockedEvents { get; set; }
        public int OpenRides { get; set; }
        public int LockedRides { get; set; }
        public bool HasOpenWomenOnly { get; set; }
        public int OpenJoinRequests { get; set; }
    }

    internal static readonly string CountsSql = $"""
        SELECT count(*) FILTER (WHERE t."Kind" = '{OutingKinds.Plan}' AND t."LockedAt" IS NULL)::int AS "OpenPlans",
               count(*) FILTER (WHERE t."Kind" = '{OutingKinds.Plan}' AND t."LockedAt" IS NOT NULL)::int AS "LockedPlans",
               count(*) FILTER (WHERE t."Kind" = '{OutingKinds.Event}' AND t."LockedAt" IS NULL)::int AS "OpenEvents",
               count(*) FILTER (WHERE t."Kind" = '{OutingKinds.Event}' AND t."LockedAt" IS NOT NULL)::int AS "LockedEvents",
               count(*) FILTER (WHERE t."Kind" = '{OutingKinds.Ride}' AND t."LockedAt" IS NULL)::int AS "OpenRides",
               count(*) FILTER (WHERE t."Kind" = '{OutingKinds.Ride}' AND t."LockedAt" IS NOT NULL)::int AS "LockedRides",
               COALESCE(bool_or(t."LockedAt" IS NULL AND t."JoinGender" = '{JoinGenders.Women}'), false) AS "HasOpenWomenOnly",
               (SELECT count(*) FROM "TripJoinRequests" r
                 WHERE r."RequesterId" = @me AND r."Status" = '{JoinRequestStatuses.Waiting}')::int AS "OpenJoinRequests"
        FROM "Trips" t
        WHERE t."OwnerUserId" = @me AND {OutingSql.Active("t")}
        """;

    public async Task<MeHead?> HeadAsync(Guid userId, CancellationToken ct = default)
    {
        // Memory caches; loaded here so ISeekerLimits.ComputeFrom(head) stays pure.
        await inputs.LoadAsync();
        var now = clock.GetUtcNow().UtcDateTime;
        var endedFrom = now - PlayRules.EndedStateWindow;
        var entitled = db.UserPlans.AsNoTracking().Where(p => p.FeatureKey == PlanFeatures.Seeker).Where(PlanRowSql.Entitled(now));
        var mapped = db.PlaySubscriptions.AsNoTracking()
            .Where(s => s.FeatureKey == PlanFeatures.Seeker && s.MappingStatus == PlayMappingStatuses.Mapped);
        var ended = db.UserPlans.AsNoTracking().Where(p => p.FeatureKey == PlanFeatures.Seeker
            && p.Source != UserPlanSources.AdminGrant && p.EndsAt >= endedFrom
            && (p.Status != UserPlanStatuses.Active || (p.PlaySubscriptionId == null && p.EndsAt <= now)));

        var profiles = db.Set<UserProfile>().AsNoTracking();

        var row = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new
            {
                u.Id,
                u.Name,
                u.Username,
                u.ProfilePhotoUrl,
                u.CreatedAt,
                u.CompletedTripsCount,
                u.FriendRequestsHeldUntil,
                u.FaceStatus,
                PhotoCount = db.UserPhotos.Count(ph => ph.UserId == u.Id),
                Plan = entitled.Where(p => p.UserId == u.Id).OrderByDescending(p => p.EndsAt)
                    .Select(p => new
                    {
                        PlanId = (Guid?)p.PlanId,
                        p.Source,
                        p.PlayState,
                        p.PlayAutoRenewEnabled,
                        p.PlayTrialEndsAt,
                        EndsAt = (DateTime?)p.EndsAt,
                    })
                    .FirstOrDefault(),
                Play = mapped.Where(s => s.UserId == u.Id).OrderByDescending(s => s.UpdatedAt)
                    .Select(s => new { s.State, s.PlanId })
                    .FirstOrDefault(),
                EndedRecently = ended.Any(p => p.UserId == u.Id),
                Profile = profiles.FirstOrDefault(p => p.UserId == u.Id),
                Now = DateTime.UtcNow,
            })
            .FirstOrDefaultAsync(ct);
        if (row is null) return null;

        var plan = row.Plan;
        var isEntitled = plan?.PlanId is not null;
        var held = !isEntitled && row.Play is { State: PlayStates.OnHold or PlayStates.Paused };
        return new MeHead(
            row.Id,
            row.Name,
            row.Username,
            row.ProfilePhotoUrl,
            row.CreatedAt,
            row.CompletedTripsCount,
            row.FriendRequestsHeldUntil,
            isEntitled ? plan!.PlanId : null,
            isEntitled ? plan!.Source : null,
            isEntitled ? plan!.PlayState : row.Play?.State,
            isEntitled && plan!.PlayAutoRenewEnabled == true,
            isEntitled && plan!.PlayTrialEndsAt is { } trialEnd && trialEnd > now,
            isEntitled ? plan!.EndsAt : null,
            row.EndedRecently,
            held ? row.Play!.PlanId : null,
            row.Profile,
            DateTime.SpecifyKind(row.Now, DateTimeKind.Utc),
            row.FaceStatus,
            row.PhotoCount);
    }

    public Task<OwnerCounts> CountsAsync(Guid userId, CancellationToken ct = default) => ReadCountsAsync(db, userId, ct);

    // Also read inside the plan pipeline transaction (end notice numbers), on the caller's context.
    public static async Task<OwnerCounts> ReadCountsAsync(ApplicationDbContext db, Guid userId, CancellationToken ct = default)
    {
        var row = (await db.Database.SqlQueryRaw<CountsRow>(CountsSql, Uuid("me", userId)).ToListAsync(ct)).FirstOrDefault();
        return row is null
            ? OwnerCounts.Zero
            : new OwnerCounts(row.OpenPlans, row.LockedPlans, row.OpenEvents, row.LockedEvents, row.HasOpenWomenOnly, row.OpenJoinRequests,
                row.OpenRides, row.LockedRides);
    }
}
