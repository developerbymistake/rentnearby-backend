using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Infrastructure.Services.Buddy;

namespace RentNearBy.Infrastructure.Services.Outings;

public sealed record HideOutcome(bool Found, bool Changed)
{
    public static readonly HideOutcome NotFound = new(false, false);
}

// POST /admin/trips/{id}/hide and /unhide (the old admin post removal, moved and extended). Hide, in ONE
// transaction: HiddenByAdminAt set, pending invites cancelled, Waiting requests closed with their join notices deleted, the
// room read-only (ITripGroupChat), the outing's notices neutralised, PlanHidden notices + push to the members, an inbox row +
// push to the owner, and the
// AdminAuditLog row written by the caller's audit step (AdminActionLog, the one writer). A tombstone is not found; a repeat
// changes nothing and writes no audit row. Admin path: lock_timeout 3 s.
public sealed class OutingHideService(
    ApplicationDbContext db, ITripGroupChat groupChat, IOutingNotices notices, INoticeWriter writer, IBuddyLiveHints hints,
    OutingMetrics metrics, ILogger<OutingHideService> logger, SocialAfterCommit? afterCommit = null)
{
    public const string PushTitle = "Plan not available";
    public const string PushBody = "A plan you joined is no longer available";

    private const string LockTimeoutSql = "SET LOCAL lock_timeout = '3s'";

    public static readonly string HideSql = $"""
        WITH t AS (
          UPDATE "Trips" SET "HiddenByAdminAt" = now(), "UpdatedAt" = now()
          WHERE "Id" = @trip AND "State" <> '{OutingStates.Deleted}' AND "HiddenByAdminAt" IS NULL
          RETURNING "Id", "OwnerUserId", "Kind"),
        inv AS (
          UPDATE "TripMembers" SET "Status" = '{TripMemberStatuses.Cancelled}', "EndedAt" = now(), "UpdatedAt" = now(), "Version" = "Version" + 1
          WHERE "TripId" IN (SELECT "Id" FROM t) AND "Status" = '{TripMemberStatuses.Invited}'
          RETURNING "UserId"),
        r AS (
          UPDATE "TripJoinRequests" SET "Status" = '{JoinRequestStatuses.Closed}', "EndedAt" = now()
          WHERE "TripId" IN (SELECT "Id" FROM t) AND "Status" = '{JoinRequestStatuses.Waiting}'
          RETURNING "RequesterId"),
        n AS (DELETE FROM "UserNotices" WHERE "Kind" = '{NoticeKinds.JoinRequest}' AND "TripId" IN (SELECT "Id" FROM t))
        SELECT EXISTS (SELECT 1 FROM "Trips" x WHERE x."Id" = @trip AND x."State" <> '{OutingStates.Deleted}') AS "Found",
               EXISTS (SELECT 1 FROM t) AS "Changed",
               (SELECT t."OwnerUserId" FROM t) AS "OwnerUserId",
               (SELECT t."Kind" FROM t) AS "Kind",
               ARRAY(SELECT r."RequesterId" FROM r) AS "Requesters",
               ARRAY(SELECT inv."UserId" FROM inv) AS "Invitees",
               ARRAY(SELECT m."UserId" FROM "TripMembers" m WHERE m."TripId" = @trip AND m."Status" = '{TripMemberStatuses.Joined}') AS "Members"
        """;

    public static readonly string UnhideSql = $"""
        WITH t AS (
          UPDATE "Trips" SET "HiddenByAdminAt" = NULL, "UpdatedAt" = now()
          WHERE "Id" = @trip AND "State" <> '{OutingStates.Deleted}' AND "HiddenByAdminAt" IS NOT NULL
          RETURNING "Id", "OwnerUserId", "Kind")
        SELECT EXISTS (SELECT 1 FROM "Trips" x WHERE x."Id" = @trip AND x."State" <> '{OutingStates.Deleted}') AS "Found",
               EXISTS (SELECT 1 FROM t) AS "Changed",
               (SELECT t."OwnerUserId" FROM t) AS "OwnerUserId",
               (SELECT t."Kind" FROM t) AS "Kind",
               ARRAY[]::uuid[] AS "Requesters", ARRAY[]::uuid[] AS "Invitees",
               ARRAY(SELECT m."UserId" FROM "TripMembers" m WHERE m."TripId" = @trip AND m."Status" = '{TripMemberStatuses.Joined}') AS "Members"
        """;

    // audit runs inside the transaction on this same scoped context, after the change and only when something changed.
    public Task<HideOutcome> HideAsync(Guid tripId, Func<CancellationToken, Task> audit, CancellationToken ct = default)
        => ApplyAsync(tripId, hidden: true, audit, ct);

    public Task<HideOutcome> UnhideAsync(Guid tripId, Func<CancellationToken, Task> audit, CancellationToken ct = default)
        => ApplyAsync(tripId, hidden: false, audit, ct);

    private async Task<HideOutcome> ApplyAsync(Guid tripId, bool hidden, Func<CancellationToken, Task> audit, CancellationToken ct)
    {
        HideRow row;
        afterCommit?.Clear();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync(LockTimeoutSql, ct);
            // trip row first (join and invite lock it too), so the hide statement's snapshot holds every request committed before it.
            await BuddyLocks.LockTripAsync(db, tripId, ct);
            row =(await db.Database.SqlQueryRaw<HideRow>(hidden ? HideSql : UnhideSql,
                new NpgsqlParameter("trip", NpgsqlDbType.Uuid) { Value = tripId }).ToListAsync(ct)).First();
            if (!row.Found) return HideOutcome.NotFound;
            if (!row.Changed)
            {
                await tx.RollbackAsync(ct);
                return new HideOutcome(true, false);
            }
            await groupChat.OnOutingHiddenAsync(tripId, hidden, ct);
            if (hidden)
            {
                await notices.NeutraliseAsync(null, tripId, ct);
                var memberIds = row.Members ?? [];
                if (memberIds.Length > 0)
                {
                    await writer.UpsertAsync(memberIds.Select(m => new NoticeUpsert(m, NoticeKinds.PlanHidden, tripId, null)).ToList(), ct);
                    await writer.PushAsync(memberIds.Select(m => HiddenPush(m, tripId)).ToList(), ct);
                }
                if (row.OwnerUserId is { } ownerId)
                    await InboxPush.WriteOnceAsync(db,
                        [InboxPushCopy.PlanHiddenOwner(ownerId, tripId, row.Kind ?? OutingKinds.Plan, DateTime.UtcNow)], ct);
            }
            await audit(ct);
            await tx.CommitAsync(ct);
        }
        if (afterCommit is not null) await afterCommit.FlushAsync(ct);
        if (hidden) writer.Wake();
        await hints.PlanWatchersAsync(tripId, OutingLive.Page);
        var members = new HashSet<Guid>(row.Members ?? []);
        if (row.OwnerUserId is { } owner) members.Add(owner);
        if (members.Count > 0) await hints.PlanChangedAsync(tripId, OutingLive.Members, members.ToList());
        var requests = new HashSet<Guid>(row.Requesters ?? []);
        requests.UnionWith(row.Invitees ?? []);
        if (requests.Count > 0 && row.OwnerUserId is { } requestsOwner) requests.Add(requestsOwner);
        if (requests.Count > 0) await hints.PlanChangedAsync(tripId, OutingLive.Requests, requests.ToList());
        metrics.Hidden(hidden);
        logger.LogInformation("outings.admin.{Action} {TripId}", hidden ? "hidden" : "unhidden", tripId);
        return new HideOutcome(true, true);
    }

    public static PushSpec HiddenPush(Guid userId, Guid tripId) => new(
        userId, NoticeKinds.PlanHidden, $"hidden:{tripId:N}:{userId:N}", PushTitle, PushBody,
        UserNotificationRoutes.MyTrips, JsonSerializer.Serialize(new Dictionary<string, string> { ["tripId"] = tripId.ToString() }),
        $"trip:{tripId:N}");

    private sealed class HideRow
    {
        public bool Found { get; set; }
        public bool Changed { get; set; }
        public Guid? OwnerUserId { get; set; }
        public string? Kind { get; set; }
        public Guid[]? Requesters { get; set; }
        public Guid[]? Invitees { get; set; }
        public Guid[]? Members { get; set; }
    }
}
