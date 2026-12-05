using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Outings.Join;

// The last seat is gone: the other waiting requests of the outing close and their requesters are told, inside the caller's
// transaction, after the trip row is locked. Nothing happens while a seat is free; a member leaving later reopens nothing.
public static class OutingSeatsFull
{
    // The owner's JoinRequest notice (slot = request id) of every closed request goes with it.
    internal static readonly string CloseSql = $"""
        WITH c AS (
          UPDATE "TripJoinRequests" r SET "Status" = '{JoinRequestStatuses.Closed}', "DecidedAt" = now(), "EndedAt" = now()
          FROM "Trips" t
          WHERE t."Id" = @trip AND t."Seats" IS NOT NULL AND t."MemberCount" >= t."Seats"
            AND r."TripId" = t."Id" AND r."Status" = '{JoinRequestStatuses.Waiting}' AND r."RequesterId" <> @joiner
          RETURNING r."Id", r."RequesterId", t."OwnerUserId", t."Kind"),
        n AS (DELETE FROM "UserNotices" u USING c WHERE u."Kind" = '{NoticeKinds.JoinRequest}' AND u."TripId" = c."Id")
        SELECT c."Id" AS "RequestId", c."RequesterId", c."OwnerUserId", c."Kind" FROM c
        """;

    // Returns the requesters whose requests closed. joinerId = Guid.Empty when no one joined (a seats edit).
    public static async Task<IReadOnlyList<Guid>> CloseWaitingAsync(
        ApplicationDbContext db, INoticeWriter notices, Guid tripId, Guid joinerId, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("OutingSeatsFull needs the caller's open transaction.");
        var closed = await db.Database.SqlQueryRaw<ClosedRow>(CloseSql, Uuid("trip", tripId), Uuid("joiner", joinerId)).ToListAsync(ct);
        if (closed.Count == 0) return [];
        await notices.UpsertAsync(closed.Select(r => new NoticeUpsert(r.RequesterId, NoticeKinds.JoinSeatsFull, tripId, r.OwnerUserId)).ToList(), ct);
        await notices.PushAsync(closed.Select(r => NudgePushCopy.SeatsFull(r.RequesterId, r.RequestId, tripId, r.Kind)).ToList(), ct);
        return closed.Select(r => r.RequesterId).ToList();
    }

    // Live hints of the closed requests, sent after the commit: the owner's list, each requester's list and open-request limit.
    public static void Hint(SocialAfterCommit afterCommit, Guid tripId, Guid ownerId, IReadOnlyList<Guid> requesters)
    {
        if (requesters.Count == 0) return;
        afterCommit.Wake();
        afterCommit.Plan(tripId, OutingLive.Requests, [ownerId, .. requesters]);
        afterCommit.Plan(null, OutingLive.Limits, [.. requesters]);
    }

    internal sealed class ClosedRow
    {
        public Guid RequestId { get; set; }
        public Guid RequesterId { get; set; }
        public Guid? OwnerUserId { get; set; }
        public string Kind { get; set; } = string.Empty;
    }
}
