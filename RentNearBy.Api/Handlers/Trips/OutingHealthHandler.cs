using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// GET /admin/outings/health (AdminOnly): counts only, never a title, a name or an id. One statement over the partial indexes
// plus the in-process feed counters.
public static class OutingHealthHandler
{
    public static readonly string CountsSql = $"""
        SELECT
          (SELECT count(*) FROM "Trips" t WHERE t."Kind" = '{OutingKinds.Plan}' AND {OutingSql.LivePublic("t")})::int AS "PublicPlans",
          (SELECT count(*) FROM "Trips" t WHERE t."Kind" = '{OutingKinds.Event}' AND {OutingSql.LivePublic("t")})::int AS "PublicEvents",
          (SELECT count(*) FROM "Trips" t WHERE t."Kind" = '{OutingKinds.Ride}' AND {OutingSql.LivePublic("t")})::int AS "PublicRides",
          (SELECT count(*) FROM "Trips" t WHERE {OutingSql.Active("t")})::int AS "Active",
          (SELECT count(*) FROM "Trips" t WHERE t."LockedAt" IS NOT NULL AND t."State" = '{OutingStates.Active}')::int AS "Locked",
          (SELECT count(*) FROM "Trips" t WHERE t."HiddenByAdminAt" IS NOT NULL AND t."State" <> '{OutingStates.Deleted}')::int AS "Hidden",
          (SELECT count(*) FROM "TripJoinRequests" r WHERE r."Status" = '{JoinRequestStatuses.Waiting}')::int AS "WaitingRequests"
        """;

    public static async Task<IResult> Health(ApplicationDbContext db, OutingMetrics metrics, OutingFeedCache cache, CancellationToken ct)
    {
        var counts = (await db.Database.SqlQueryRaw<CountsRow>(CountsSql).ToListAsync(ct)).First();
        var stats = metrics.Snapshot();
        return OkResponse(new OutingHealthDto
        {
            PublicPlans = counts.PublicPlans,
            PublicEvents = counts.PublicEvents,
            PublicRides = counts.PublicRides,
            Active = counts.Active,
            Locked = counts.Locked,
            Hidden = counts.Hidden,
            WaitingRequests = counts.WaitingRequests,
            FeedWarm = cache.Warm,
            Feeds = stats.Feeds,
            FeedMeanMs = Math.Round(stats.FeedMeanMs, 1),
            FeedSlow = stats.FeedSlow,
            CacheHits = stats.CacheHits,
            CacheMisses = stats.CacheMisses,
            PageQueries = stats.PageQueries,
            LastSeatDrift = stats.LastSeatDrift,
            LastSeatAuditAt = stats.LastSeatAuditAt,
        });
    }

    public sealed class OutingHealthDto
    {
        public int PublicPlans { get; set; }
        public int PublicEvents { get; set; }
        public int PublicRides { get; set; }
        public int Active { get; set; }
        public int Locked { get; set; }
        public int Hidden { get; set; }
        public int WaitingRequests { get; set; }
        public bool FeedWarm { get; set; }
        public long Feeds { get; set; }
        public double FeedMeanMs { get; set; }
        public long FeedSlow { get; set; }
        public long CacheHits { get; set; }
        public long CacheMisses { get; set; }
        public long PageQueries { get; set; }
        public int? LastSeatDrift { get; set; }
        public DateTime? LastSeatAuditAt { get; set; }
    }

    private sealed class CountsRow
    {
        public int PublicPlans { get; set; }
        public int PublicEvents { get; set; }
        public int PublicRides { get; set; }
        public int Active { get; set; }
        public int Locked { get; set; }
        public int Hidden { get; set; }
        public int WaitingRequests { get; set; }
    }
}
