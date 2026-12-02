using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings.Join;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Requests;

// GET /requests/inbox: the LIVE requests waiting for the caller (not notices): friend requests received, join requests waiting
// on his outings, invites to outings. ONE statement: UNION ALL of three LIMIT @take keyset scans ordered (CreatedAt DESC, Id DESC)
// on ix_friendrequests_to_pending, ix_tripjoinrequests_owner_waiting and ix_tripmembers_user_invited; people and outings are
// joined once over the merged page. A person in a block with the caller is left out.
public sealed class RequestsInboxReader(ApplicationDbContext db, IPaymentFeatureReader payment, TimeProvider clock)
{
    private static readonly string InboxSql = $"""
        WITH x AS (
          (SELECT '{RequestInboxKinds.Friend}'::text AS "Kind", fr."Id", fr."FromUserId" AS "PersonId", NULL::uuid AS "TripId",
                  NULL::text AS "Note", fr."CreatedAt"
           FROM {FriendSql.FriendRequests} fr
           WHERE fr."ToUserId" = @me AND fr."Status" = '{FriendRequestStatuses.Pending}' AND fr."ExpiresAt" > now()
             AND (@first OR (fr."CreatedAt", fr."Id") < (@at, @id))
           ORDER BY fr."CreatedAt" DESC, fr."Id" DESC LIMIT @take)
          UNION ALL
          (SELECT '{RequestInboxKinds.Join}'::text, jr."Id", jr."RequesterId", jr."TripId", jr."Note", jr."CreatedAt"
           FROM "TripJoinRequests" jr
           WHERE jr."OwnerUserId" = @me AND jr."Status" = '{JoinRequestStatuses.Waiting}'
             AND (@first OR (jr."CreatedAt", jr."Id") < (@at, @id))
           ORDER BY jr."CreatedAt" DESC, jr."Id" DESC LIMIT @take)
          UNION ALL
          (SELECT '{RequestInboxKinds.Invite}'::text, m."Id", m."InvitedByUserId", m."TripId", NULL::text, m."InvitedAt"
           FROM "TripMembers" m
           WHERE m."UserId" = @me AND m."Status" = '{TripMemberStatuses.Invited}' AND m."InviteExpiresAt" > now()
             AND (@first OR (m."InvitedAt", m."Id") < (@at, @id))
           ORDER BY m."InvitedAt" DESC, m."Id" DESC LIMIT @take))
        SELECT x."Kind", x."Id", x."TripId", x."Note", x."CreatedAt", t."Title" AS "TripTitle", t."Kind" AS "TripKind",
               {OutingPeople.Columns("u", "p")}
        FROM x
        JOIN "Users" u ON u."Id" = x."PersonId" AND {ActiveSeeker("u")}
        LEFT JOIN "UserProfiles" p ON p."UserId" = u."Id"
        LEFT JOIN "Trips" t ON t."Id" = x."TripId"
        WHERE NOT {BlockedEitherWay("@me", "x.\"PersonId\"")}
          AND (x."TripId" IS NULL OR (t."Id" IS NOT NULL AND {OutingSql.Visible("t")} AND t."HiddenByAdminAt" IS NULL))
        ORDER BY x."CreatedAt" DESC, x."Id" DESC
        LIMIT @take
        """;

    public async Task<PageDto<RequestInboxRowDto>> PageAsync(Guid me, (DateTime At, Guid Id, int Depth)? cursor, int limit, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<Row>(InboxSql, Uuid("me", me), Bool("first", cursor is null),
            At("at", cursor?.At ?? DateTime.UtcNow), Uuid("id", cursor?.Id ?? Guid.Empty), Int("take", limit + 1)).ToListAsync(ct);
        var paymentOn = (await payment.GetAsync()).Enabled;
        var today = IstTime.TodayIst(clock.GetUtcNow().UtcDateTime);
        var page = rows.Take(limit).ToList();
        var last = page.LastOrDefault();
        return new PageDto<RequestInboxRowDto>
        {
            Items = page.Select(r => new RequestInboxRowDto
            {
                Kind = r.Kind,
                Id = r.Id,
                Person = OutingPeople.Lite(r, today, paymentOn),
                TripId = r.TripId,
                TripTitle = r.TripId is null ? null : r.TripTitle,
                TripKind = r.TripKind is { } k ? OutingKinds.ToWire(k) : null,
                Note = r.Note,
                CreatedAt = Utc(r.CreatedAt),
            }).ToList(),
            NextCursor = rows.Count > limit && last is not null ? KeysetCursor.Sign(last.CreatedAt, last.Id, (cursor?.Depth ?? 1) + 1) : null,
        };
    }

    private sealed class Row : OutingPersonCols
    {
        public string Kind { get; set; } = string.Empty;
        public Guid Id { get; set; }
        public Guid? TripId { get; set; }
        public string? Note { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? TripTitle { get; set; }
        public string? TripKind { get; set; }
    }
}
