using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Infrastructure.Services.Outings;

// ARCH 5.21, in the deletion transaction, every step set-based (the statement count never grows with the number of outings).
// Outings he JOINED: his member row ends through the member-gone path before the Users cascade removes it: the seat goes back
// through IOutingSeats, the chat member row ends, his notices of the outing go, the pending invites he holds are cancelled
// (his Waiting join requests were closed by SocialDeletionParticipant, order 25).
// Outings he OWNS: each becomes a tombstone: members removed (MemberCount 0), pending invites cancelled, Waiting join requests
// Closed, State D + DeletedAt; OwnerUserId becomes NULL through the FK when the Users row goes. Members get PlanDeleted (notice
// + one push, no title); the rooms close and the outings' other notices are neutralised. Purge after 30 days (retention).
// All trip rows (joined and owned) are locked first, in id order, in one statement.
public sealed class OutingDeletionParticipant(
    ApplicationDbContext db, INoticeWriter notices, ITripGroupChat groupChat, IOutingNotices outingNotices, IOutingSeats seats,
    SocialAfterCommit? afterCommit = null) : IAccountDeletionParticipant
{
    internal static readonly string OwnedSql = $"""
        SELECT t."Id" AS "Value" FROM "Trips" t WHERE t."OwnerUserId" = @me AND t."State" <> '{OutingStates.Deleted}'
        """;

    internal static readonly string JoinedSql = $"""
        SELECT m."TripId" AS "Value" FROM "TripMembers" m WHERE m."UserId" = @me AND m."Status" = '{TripMemberStatuses.Joined}'
        """;

    // Re-checked under the trip locks: only a row still Joined moves, and only its outing gets a seat back.
    internal static readonly string LeaveJoinedSql = $"""
        UPDATE "TripMembers" m SET "Status" = '{TripMemberStatuses.Left}', "EndedAt" = now(), "UpdatedAt" = now(), "Version" = m."Version" + 1
        FROM "Trips" t
        WHERE t."Id" = m."TripId" AND m."UserId" = @me AND m."TripId" = ANY(@trips) AND m."Status" = '{TripMemberStatuses.Joined}'
        RETURNING m."TripId", t."OwnerUserId", (t."State" = '{OutingStates.Active}') AS "Active"
        """;

    internal static readonly string MyInvitesSql = $"""
        UPDATE "TripMembers" m SET "Status" = '{TripMemberStatuses.Cancelled}', "EndedAt" = now(), "UpdatedAt" = now(), "Version" = m."Version" + 1
        WHERE m."UserId" = @me AND m."Status" = '{TripMemberStatuses.Invited}'
        """;

    internal static readonly string MembersSql = $"""
        UPDATE "TripMembers" m SET "Status" = '{TripMemberStatuses.Removed}', "EndedAt" = now(), "UpdatedAt" = now(), "Version" = m."Version" + 1
        WHERE m."TripId" = ANY(@trips) AND m."Status" = '{TripMemberStatuses.Joined}'
        RETURNING m."TripId", m."UserId", (SELECT t."Kind" FROM "Trips" t WHERE t."Id" = m."TripId") AS "Kind"
        """;

    internal static readonly string InvitesSql = $"""
        UPDATE "TripMembers" m SET "Status" = '{TripMemberStatuses.Cancelled}', "EndedAt" = now(), "UpdatedAt" = now(), "Version" = m."Version" + 1
        WHERE m."TripId" = ANY(@trips) AND m."Status" = '{TripMemberStatuses.Invited}'
        """;

    internal static readonly string RequestsSql = $"""
        UPDATE "TripJoinRequests" SET "Status" = '{JoinRequestStatuses.Closed}', "EndedAt" = now()
        WHERE "TripId" = ANY(@trips) AND "Status" = '{JoinRequestStatuses.Waiting}'
        """;

    internal static readonly string TombstoneSql = $"""
        UPDATE "Trips" SET "State" = '{OutingStates.Deleted}', "DeletedAt" = now(), "MemberCount" = 0, "UpdatedAt" = now()
        WHERE "Id" = ANY(@trips) AND "State" <> '{OutingStates.Deleted}'
        """;

    private bool _pushed;

    public int Order => 35;

    public Task<IReadOnlyList<AccountDeletionBlock>> CheckAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AccountDeletionBlock>>([]);

    public async Task OnDeletingAsync(Guid userId, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync(MyInvitesSql, [FriendDb.Uuid("me", userId)], ct);
        var owned = await db.Database.SqlQueryRaw<Guid>(OwnedSql, FriendDb.Uuid("me", userId)).ToListAsync(ct);
        var joined = (await db.Database.SqlQueryRaw<Guid>(JoinedSql, FriendDb.Uuid("me", userId)).ToListAsync(ct)).Except(owned).ToList();
        if (owned.Count == 0 && joined.Count == 0) return;
        await BuddyLocks.LockTripsAsync(db, owned.Concat(joined), ct);
        if (joined.Count > 0) await LeaveJoinedAsync(userId, joined, ct);
        if (owned.Count > 0) await TombstoneOwnedAsync(owned, ct);
    }

    private async Task LeaveJoinedAsync(Guid userId, List<Guid> joined, CancellationToken ct)
    {
        var left = await db.Database.SqlQueryRaw<LeftRow>(LeaveJoinedSql, FriendDb.Uuid("me", userId), FriendDb.Uuids("trips", joined)).ToListAsync(ct);
        if (left.Count == 0) return;
        var trips = left.Select(l => l.TripId).ToList();
        await seats.GiveBackEachAsync(trips, ct);
        await ExpenseRequestCleanup.DropForMemberAsync(db, userId, trips, ct);
        await groupChat.OnMemberGoneFromAsync(userId, trips, ct);
        await outingNotices.NeutraliseEachAsync(userId, trips, ct);
        if (afterCommit is null) return;
        foreach (var row in left.Where(l => l.Active))
        {
            if (row.OwnerUserId is { } owner) afterCommit.Plan(row.TripId, OutingLive.Members, owner);
            afterCommit.Watchers(row.TripId, OutingLive.Page);
        }
    }

    private async Task TombstoneOwnedAsync(List<Guid> owned, CancellationToken ct)
    {
        var members = await db.Database.SqlQueryRaw<MemberRow>(MembersSql, FriendDb.Uuids("trips", owned)).ToListAsync(ct);
        await db.Database.ExecuteSqlRawAsync(InvitesSql, [FriendDb.Uuids("trips", owned)], ct);
        await db.Database.ExecuteSqlRawAsync(RequestsSql, [FriendDb.Uuids("trips", owned)], ct);
        await db.Database.ExecuteSqlRawAsync(TombstoneSql, [FriendDb.Uuids("trips", owned)], ct);
        await groupChat.OnOutingsDeletedAsync(owned, ct);
        await ExpenseRequestCleanup.DropForTripsAsync(db, owned, ct);
        await outingNotices.NeutraliseEachAsync(null, owned, ct);
        if (members.Count == 0) return;
        await notices.UpsertAsync(members.Select(m => new NoticeUpsert(m.UserId, NoticeKinds.PlanDeleted, m.TripId, null)).ToList(), ct);
        await notices.PushAsync(members.Select(m => BuddyPushCopy.PlanDeletedForMember(m.UserId, m.TripId, m.Kind)).ToList(), ct);
        _pushed = true;
    }

    public async Task AfterCommitAsync(Guid userId, CancellationToken ct = default)
    {
        if (_pushed) notices.Wake();
        if (afterCommit is not null) await afterCommit.FlushAsync(ct);
    }

    private sealed class MemberRow
    {
        public Guid TripId { get; set; }
        public Guid UserId { get; set; }
        public string Kind { get; set; } = string.Empty;
    }

    private sealed class LeftRow
    {
        public Guid TripId { get; set; }
        public Guid? OwnerUserId { get; set; }
        public bool Active { get; set; }
    }
}
