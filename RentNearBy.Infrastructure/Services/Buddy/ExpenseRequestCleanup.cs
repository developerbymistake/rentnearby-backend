using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Buddy;

// Set-based, on the caller's transaction.
public static class ExpenseRequestCleanup
{
    internal static readonly string SyncNoticeSql = $"""
        WITH w AS (
          SELECT t.id AS trip, count(r."RequesterId")::int AS n,
                 CASE WHEN count(DISTINCT r."RequesterId") = 1 THEN min(r."RequesterId"::text)::uuid END AS actor
          FROM unnest(@trips) AS t(id)
          LEFT JOIN (SELECT q."TripId", q."RequesterId" FROM "TripExpenseRequests" q
                     JOIN "TripMembers" m ON m."TripId" = q."TripId" AND m."UserId" = q."RequesterId" AND m."Status" = '{TripMemberStatuses.Joined}'
                     WHERE q."TripId" = ANY(@trips) AND q."Status" = '{ExpenseRequestStatuses.Waiting}') r ON r."TripId" = t.id
          GROUP BY t.id
        ), del AS (
          DELETE FROM "UserNotices" n USING w WHERE n."TripId" = w.trip AND n."Kind" = '{NoticeKinds.ExpenseRequests}' AND w.n = 0
        )
        UPDATE "UserNotices" n SET "Amount" = w.n, "ActorUserId" = w.actor
        FROM w WHERE n."TripId" = w.trip AND n."Kind" = '{NoticeKinds.ExpenseRequests}' AND w.n > 0
        """;

    internal static readonly string DropMemberSql = $"""
        DELETE FROM "TripExpenseRequests"
        WHERE "TripId" = ANY(@trips) AND "RequesterId" = @user AND "Status" = '{ExpenseRequestStatuses.Waiting}'
        """;

    internal static readonly string DropTripsSql = $"""
        WITH r AS (DELETE FROM "TripExpenseRequests" WHERE "TripId" = ANY(@trips))
        DELETE FROM "UserNotices" WHERE "TripId" = ANY(@trips) AND "Kind" = '{NoticeKinds.ExpenseRequests}'
        """;

    public static Task SyncNoticeAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
        => db.Database.ExecuteSqlRawAsync(SyncNoticeSql, [Trips(tripIds)], ct);

    public static async Task DropForMemberAsync(ApplicationDbContext db, Guid userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        var rows = await db.Database.ExecuteSqlRawAsync(DropMemberSql,
            [Trips(tripIds), new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = userId }], ct);
        if (rows > 0) await SyncNoticeAsync(db, tripIds, ct);
    }

    public static Task DropForTripsAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
        => db.Database.ExecuteSqlRawAsync(DropTripsSql, [Trips(tripIds)], ct);

    private static NpgsqlParameter Trips(IReadOnlyCollection<Guid> ids)
        => new("trips", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids.ToArray() };
}
