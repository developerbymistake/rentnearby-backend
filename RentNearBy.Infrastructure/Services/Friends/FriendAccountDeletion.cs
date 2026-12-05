using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy;

namespace RentNearBy.Infrastructure.Services.Friends;

// Account deletion, Order 20: notices left only by his requests go, his friends' FriendCount drops by one, his blocks go both
// ways (the blockers were copied into DeletedAccountRecords first). FriendRequests and Friendships go by FK cascade.
public sealed class FriendAccountDeletion(ApplicationDbContext db) : IAccountDeletionParticipant
{
    private static readonly string DeleteNoticesSql = $"""
        DELETE FROM "UserNotices" n
        WHERE n."Kind" IN ('{NoticeKinds.FriendRequest}', '{NoticeKinds.FriendReqWaiting}') AND n."TripId" = '{NoticeKinds.NoTrip}'
          AND n."UserId" IN (SELECT r."ToUserId" FROM {FriendSql.FriendRequests} r WHERE r."FromUserId" = @me AND r."Status" = '{FriendRequestStatuses.Pending}')
          AND NOT EXISTS (SELECT 1 FROM {FriendSql.FriendRequests} o
                          WHERE o."ToUserId" = n."UserId" AND o."FromUserId" <> @me
                            AND o."Status" = '{FriendRequestStatuses.Pending}' AND o."ExpiresAt" > now())
        """;

    private static readonly string FriendCountSql = $"""
        UPDATE "UserProfiles" p SET "FriendCount" = GREATEST(p."FriendCount" - 1, 0)
        WHERE p."UserId" IN (SELECT f."FriendUserId" FROM {FriendSql.Friendships} f WHERE f."UserId" = @me)
        """;

    private const string DeleteBlocksSql = """DELETE FROM "UserBlocks" WHERE "BlockerId" = @me OR "BlockedId" = @me""";

    // Everyone he shares a pair lock with: friends and open requests either way.
    internal static readonly string PartnersSql = $"""
        SELECT f."FriendUserId" AS "Value" FROM {FriendSql.Friendships} f WHERE f."UserId" = @me
        UNION SELECT r."ToUserId" FROM {FriendSql.FriendRequests} r WHERE r."FromUserId" = @me AND r."Status" = '{FriendRequestStatuses.Pending}'
        UNION SELECT r."FromUserId" FROM {FriendSql.FriendRequests} r WHERE r."ToUserId" = @me AND r."Status" = '{FriendRequestStatuses.Pending}'
        """;

    public int Order => 20;

    // Read without locks, then every pair lock in one sorted statement, before the Users row lock.
    public async Task LockAsync(Guid userId, CancellationToken ct = default)
    {
        var partners = await db.Database.SqlQueryRaw<Guid>(PartnersSql, FriendDb.Uuid("me", userId)).ToListAsync(ct);
        if (partners.Count > 0) await BuddyLocks.LockPairsAsync(db, userId, partners, ct);
    }

    public Task<IReadOnlyList<AccountDeletionBlock>> CheckAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AccountDeletionBlock>>([]);

    public async Task OnDeletingAsync(Guid userId, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync(DeleteNoticesSql, [FriendDb.Uuid("me", userId)], ct);
        await db.Database.ExecuteSqlRawAsync(FriendCountSql, [FriendDb.Uuid("me", userId)], ct);
        await db.Database.ExecuteSqlRawAsync(DeleteBlocksSql, [FriendDb.Uuid("me", userId)], ct);
    }

    public Task AfterCommitAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
}
