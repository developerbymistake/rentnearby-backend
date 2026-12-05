using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Friends;

// Hourly: overdue Pending requests -> Expired, then the FriendRequest notices of receivers with nothing left. One statement per batch.
public sealed class FriendRequestExpiryJob(ApplicationDbContext db) : IBuddyFeatureJob
{
    internal static readonly string ExpireBatchSql = $"""
        WITH expired AS (
          UPDATE {FriendSql.FriendRequests} SET "Status" = '{FriendRequestStatuses.Expired}', "EndedAt" = now()
          WHERE "Id" IN (SELECT "Id" FROM {FriendSql.FriendRequests}
                         WHERE "Status" = '{FriendRequestStatuses.Pending}' AND "ExpiresAt" <= now()
                         ORDER BY "ExpiresAt" LIMIT @batch FOR NO KEY UPDATE SKIP LOCKED)
          RETURNING "ToUserId"
        ), gone AS (
          DELETE FROM "UserNotices" n
          WHERE n."Kind" IN ('{NoticeKinds.FriendRequest}', '{NoticeKinds.FriendReqWaiting}') AND n."TripId" = '{NoticeKinds.NoTrip}'
            AND n."UserId" IN (SELECT DISTINCT e."ToUserId" FROM expired e)
            AND NOT EXISTS (SELECT 1 FROM {FriendSql.FriendRequests} r
                            WHERE r."ToUserId" = n."UserId" AND r."Status" = '{FriendRequestStatuses.Pending}' AND r."ExpiresAt" > now())
        )
        SELECT count(*)::int AS "Value" FROM expired
        """;

    public string Name => "friend-request-expiry";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public TimeOnly? DailyAtIst => null;

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var total = 0;
        int batch;
        do // batch-loop
        {
            batch = (await db.Database.SqlQueryRaw<int>(ExpireBatchSql, FriendDb.Int("batch", BuddyLimits.JobBatchSize)).ToListAsync(ct))[0]; // batch-loop
            total += batch;
        } while (batch == BuddyLimits.JobBatchSize && !ct.IsCancellationRequested);
        return total;
    }
}
