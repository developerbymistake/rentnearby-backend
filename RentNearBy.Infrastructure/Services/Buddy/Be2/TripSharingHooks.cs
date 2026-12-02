using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Buddy.Be2;

// The seam calls of the outing core (owner page block, edit, delete). Never writes Trips. Pushes name the owner's first name
// only (OutingPushCopy), never the title.
public sealed class TripSharingHooks(
    ApplicationDbContext db, ITripMoneyCards money, INoticeWriter notices, IBuddyLiveHints hints, TimeProvider clock,
    ILogger<TripSharingHooks> logger) : ITripSharingHooks
{
    private static readonly string SharingSql = $"""
        SELECT x."UserId", x."Name", x."IsOwner", x."PhotoUrl", t."StartDate", t."EndDate", t."MemberCount",
               (SELECT count(*)::int FROM "TripMembers" w WHERE w."TripId" = @trip AND w."Status" = '{TripMemberStatuses.Invited}'
                  AND w."InviteExpiresAt" > now()) AS "PendingInvites"
        FROM (
          SELECT t0."OwnerUserId" AS "UserId", COALESCE(u."Name", '') AS "Name", TRUE AS "IsOwner", NULL::timestamptz AS "JoinedAt",
                 u."ProfilePhotoUrl" AS "PhotoUrl"
          FROM "Trips" t0 JOIN "Users" u ON u."Id" = t0."OwnerUserId"
          WHERE t0."Id" = @trip AND t0."OwnerUserId" = @owner
          UNION ALL
          (SELECT m."UserId", COALESCE(u."Name", ''), FALSE, m."JoinedAt", u."ProfilePhotoUrl"
           FROM "TripMembers" m JOIN "Users" u ON u."Id" = m."UserId"
           WHERE m."TripId" = @trip AND m."Status" = '{TripMemberStatuses.Joined}'
           ORDER BY m."JoinedAt", m."UserId"
           LIMIT 2)
        ) x
        JOIN "Trips" t ON t."Id" = @trip AND t."OwnerUserId" = @owner
        ORDER BY x."IsOwner" DESC, x."JoinedAt" NULLS FIRST, x."UserId"
        """;

    private static readonly string MembersSql = $"""
        SELECT m."UserId", t."Kind", COALESCE(o."Name", '') AS "OwnerName"
        FROM "TripMembers" m
        JOIN "Trips" t ON t."Id" = m."TripId"
        JOIN "Users" o ON o."Id" = t."OwnerUserId"
        WHERE m."TripId" = @trip AND t."OwnerUserId" = @owner AND m."Status" = '{TripMemberStatuses.Joined}'
        """;

    private static readonly string[] KeepOnDelete = [NoticeKinds.PlanDeleted];

    // The outing's Waiting join requests end Closed with the calm JoinDeclined row (no push); their owner rows key on the
    // REQUEST id (RefId = outing), so they are deleted here. Returns the requesters who were waiting.
    private static readonly string JoinRequestsGoneSql = $"""
        WITH r AS (
          UPDATE "TripJoinRequests" j SET "Status" = '{JoinRequestStatuses.Closed}', "EndedAt" = now()
          WHERE j."TripId" = @trip AND j."Status" = '{JoinRequestStatuses.Waiting}'
          RETURNING j."Id", j."RequesterId"),
        n AS (DELETE FROM "UserNotices" WHERE "Kind" = '{NoticeKinds.JoinRequest}' AND ("TripId" IN (SELECT "Id" FROM r) OR "RefId" = @trip))
        SELECT DISTINCT r."RequesterId" AS "Value" FROM r
        """;

    private List<Guid> _requestersOfDeleted = [];
    private Guid _deletedTrip;

    // 1 statement + money cards (2).
    public Task<TripSharingBlockDto?> GetSharingAsync(Guid tripId, Guid ownerId, CancellationToken ct = default)
        => BuildAsync(tripId, ownerId, readMoney: true, ct);

    // 1 statement: a brand-new outing has no members and no expenses.
    public Task<TripSharingBlockDto?> GetNewTripSharingAsync(Guid tripId, Guid ownerId, CancellationToken ct = default)
        => BuildAsync(tripId, ownerId, readMoney: false, ct);

    private async Task<TripSharingBlockDto?> BuildAsync(Guid tripId, Guid ownerId, bool readMoney, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<SharingRow>(SharingSql, Uuid("trip", tripId), Uuid("owner", ownerId)).ToListAsync(ct);
        if (rows.Count == 0) return null;
        var head = rows[0];
        var card = readMoney ? (await money.GetCardsAsync([tripId], ownerId, ct)).GetValueOrDefault(tripId) : null;
        var days = head is { StartDate: { } s, EndDate: { } e } ? e.DayNumber - s.DayNumber + 1 : 0;
        return new TripSharingBlockDto
        {
            TravellerCount = 1 + head.MemberCount,
            ViewerCount = head.MemberCount,
            PendingInvites = head.PendingInvites,
            FirstTravellers = rows.Take(3).Select(r => new TravellerChipDto
            {
                UserId = r.UserId, Name = r.Name, Initial = MoneyPeople.Initial(r.Name),
                PhotoUrl = CloudinaryThumb.Apply(r.PhotoUrl, CloudinaryThumb.PersonFace),
            }).ToList(),
            Expenses = TripViewerProjection.Card(card, head.StartDate, days, TripSharingRules.TodayIst(clock.GetUtcNow().UtcDateTime)),
        };
    }

    // After the edit commit: one PlanUpdated row per member upserted in place, plus the coalesced, delayed push. Never throws.
    public async Task OnPlanSavedAsync(Guid tripId, Guid ownerId, int? changedDay = null, CancellationToken ct = default)
    {
        try
        {
            var members = await ReadMembersAsync(tripId, ownerId, ct);
            await hints.PlanWatchersAsync(tripId, OutingLive.Page);
            if (members.Count == 0) return;
            var now = clock.GetUtcNow().UtcDateTime;
            await notices.UpsertAsync(members.Select(m => new NoticeUpsert(m.UserId, NoticeKinds.PlanUpdated, tripId, ownerId, null, changedDay)).ToList(), ct);
            await notices.PushAsync(members.Select(m => OutingPushCopy.Updated(m.UserId, tripId, m.Kind, m.OwnerName, now)).ToList(), ct);
            notices.Wake();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "outing.plan_saved_hook failed for trip {TripId}", tripId);
        }
    }

    // Inside the delete transaction, after the trip lock: PlanDeleted notices + pushes to joined members, other notices gone.
    public async Task<int> OnTripDeletingAsync(Guid tripId, Guid ownerId, CancellationToken ct = default)
    {
        var members = await ReadMembersAsync(tripId, ownerId, ct);
        await notices.DeleteForTripAsync(tripId, KeepOnDelete, ct);
        _deletedTrip = tripId;
        _requestersOfDeleted = await db.Database.SqlQueryRaw<Guid>(JoinRequestsGoneSql, Uuid("trip", tripId)).ToListAsync(ct);
        if (_requestersOfDeleted.Count > 0)
            await notices.UpsertAsync(_requestersOfDeleted.Select(r => new NoticeUpsert(r, NoticeKinds.JoinDeclined, tripId, ownerId)).ToList(), ct);
        if (members.Count == 0) return 0;
        await notices.UpsertAsync(members.Select(m => new NoticeUpsert(m.UserId, NoticeKinds.PlanDeleted, tripId, ownerId)).ToList(), ct);
        await notices.PushAsync(members.Select(m => OutingPushCopy.Deleted(m.UserId, tripId, m.Kind, m.OwnerName)).ToList(), ct);
        return members.Count;
    }

    public async Task AfterTripDeletedAsync(CancellationToken ct = default)
    {
        if (_requestersOfDeleted.Count == 0) return;
        try
        {
            await hints.PlanChangedAsync(_deletedTrip, OutingLive.Requests, _requestersOfDeleted);
            await hints.PlanChangedAsync(null, OutingLive.Limits, _requestersOfDeleted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "outing.trip_deleted_hint failed");
        }
        finally
        {
            _requestersOfDeleted = [];
        }
    }

    private Task<List<MemberRow>> ReadMembersAsync(Guid tripId, Guid ownerId, CancellationToken ct)
        => db.Database.SqlQueryRaw<MemberRow>(MembersSql, Uuid("trip", tripId), Uuid("owner", ownerId)).ToListAsync(ct);

    private sealed class SharingRow
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsOwner { get; set; }
        public string? PhotoUrl { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
        public short MemberCount { get; set; }
        public int PendingInvites { get; set; }
    }

    private sealed class MemberRow
    {
        public Guid UserId { get; set; }
        public string Kind { get; set; } = OutingKinds.Plan;
        public string OwnerName { get; set; } = string.Empty;
    }
}
