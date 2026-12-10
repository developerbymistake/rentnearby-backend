using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Outings.Invite;
using RentNearBy.Infrastructure.Services.Friends;

namespace RentNearBy.Infrastructure.Services.Outings;

// ARCH 5.16 (d), inside the block transaction after the pair lock: the owner blocks a member = Remove (banned); a member
// blocks the owner = Leave. Same transaction: seat given back, chat membership ends, that person's notices of the outing go.
// A member removed this way who came with the link: the invite code rotates too (ARCH 5.11), as in the owner's Remove.
// Co-members who block each other stay members (reads hide them from each other).
public sealed class OutingBlockParticipant(
    ApplicationDbContext db, IOutingSeats seats, ITripGroupChat groupChat, IOutingNotices outingNotices, IOutingWatch? watch = null)
    : IUserBlockParticipant
{
    internal static readonly string AffectedSql = $"""
        SELECT m."TripId", m."UserId", (t."OwnerUserId" = @a) AS "ByOwner"
        FROM "TripMembers" m JOIN "Trips" t ON t."Id" = m."TripId"
        WHERE m."Status" = '{TripMemberStatuses.Joined}' AND t."State" <> '{OutingStates.Deleted}'
          AND ((t."OwnerUserId" = @a AND m."UserId" = @b) OR (t."OwnerUserId" = @b AND m."UserId" = @a))
        """;

    // Re-checked after the trip locks: only a row still Joined moves (and only then a seat is given back).
    internal static readonly string EndSql = $"""
        UPDATE "TripMembers" SET "Status" = @status, "EndedAt" = now(), "UpdatedAt" = now(), "Version" = "Version" + 1
        WHERE "TripId" = @trip AND "UserId" = @user AND "Status" = '{TripMemberStatuses.Joined}'
        RETURNING "JoinedVia" AS "Value"
        """;

    public async Task OnBlockedAsync(Guid blockerId, Guid blockedId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<Row>(AffectedSql, FriendDb.Uuid("a", blockerId), FriendDb.Uuid("b", blockedId)).ToListAsync(ct);
        if (rows.Count == 0) return;
        await BuddyLocks.LockTripsAsync(db, rows.Select(r => r.TripId), ct);
        foreach (var r in rows) // batch-loop: the outings the two share as owner and member, a handful at most
        {
            var status = r.ByOwner ? TripMemberStatuses.Removed : TripMemberStatuses.Left;
            var via = (await db.Database.SqlQueryRaw<string>(EndSql,
                FriendDb.Uuid("trip", r.TripId), FriendDb.Uuid("user", r.UserId), FriendDb.Text("status", status)).ToListAsync(ct)).FirstOrDefault();
            if (via is null) continue;
            await seats.GiveBackAsync(r.TripId, ct);
            await ExpenseRequestCleanup.DropForMemberAsync(db, r.UserId, [r.TripId], ct);
            if (r.ByOwner && via == TripJoinedVia.Link)
                await OutingInviteLinkService.RotateAfterRemoveAsync(db, r.TripId, ct);
            await groupChat.OnMemberGoneAsync(r.TripId, r.UserId, r.ByOwner ? ChatLockReasons.Removed : ChatLockReasons.Left, ct);
            await outingNotices.NeutraliseAsync(r.UserId, r.TripId, ct);
            // The live watch group ends now (never throws); after a rollback the app simply watches again on its next page open.
            if (watch is not null) await watch.EndAsync(r.UserId, r.TripId, ct);
        }
    }

    private sealed class Row
    {
        public Guid TripId { get; set; }
        public Guid UserId { get; set; }
        public bool ByOwner { get; set; }
    }
}
