using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Friends;

// GET /friends/quota: the same numbers the send refuses with, from ONE statement (no Redis: a flush never changes the answer).
public sealed class FriendQuotaReader(ApplicationDbContext db, ISeekerLimits seekerLimits)
{
    internal static readonly string QuotaSql = $"""
        SELECT me."CreatedAt" AS "CreatedAt", me."FriendRequestsHeldUntil" AS "HeldUntil", d."Used", d."OldestUsed",
               w."Waiting", w."OldestWaitingEnds", now() AS "Now"
        FROM "Users" me
        LEFT JOIN LATERAL (
          SELECT count(*)::int AS "Used", min(y."CreatedAt") AS "OldestUsed" FROM (
            SELECT z."CreatedAt" FROM {FriendSql.FriendRequests} z
            WHERE z."FromUserId" = @me AND z."CreatedAt" > now() - interval '24 hours'
            ORDER BY z."CreatedAt" DESC
            LIMIT CASE WHEN me."CreatedAt" > now() - interval '{OutingLimits.NewAccountHours} hours' THEN LEAST(@max, {OutingLimits.NewAccountFriendRequests}) ELSE @max END) y) d ON TRUE
        LEFT JOIN LATERAL (
          SELECT count(*)::int AS "Waiting", min(x."ExpiresAt") AS "OldestWaitingEnds" FROM {FriendSql.FriendRequests} x
          WHERE x."FromUserId" = @me AND {FriendDb.SentLive("x.")} AND {FriendDb.WaitingFilter("x.")}) w ON TRUE
        WHERE me."Id" = @me
        """;

    public async Task<FriendQuotaDto?> ReadAsync(Guid me, CancellationToken ct = default)
    {
        var limits = await seekerLimits.GetAsync(me, ct);
        var row = (await db.Database.SqlQueryRaw<Row>(QuotaSql, FriendDb.Uuid("me", me), FriendDb.Int("max", Math.Max(1, limits.FriendRequestsPerDay)))
            .ToListAsync(ct)).FirstOrDefault();
        if (row is null) return null;
        var now = DateTime.SpecifyKind(row.Now, DateTimeKind.Utc);
        var max = FriendRules.DailyMax(limits.FriendRequestsPerDay, row.CreatedAt, now);
        return new FriendQuotaDto
        {
            Used = Math.Min(row.Used, max),
            Max = max,
            AvailableAt = FriendRules.DailyAvailableAt(row.Used, max, Utc(row.OldestUsed), now),
            Waiting = row.Waiting,
            WaitingMax = FriendLimits.MaxWaitingSent,
            WaitingFreesAt = FriendRules.WaitingFreesAt(row.Waiting, Utc(row.OldestWaitingEnds)),
            CanUpgrade = limits.CanUpgrade,
            HeldUntil = row.HeldUntil is { } h && h > row.Now ? Utc(h) : null,
            ServerNow = now,
        };
    }

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    private sealed class Row
    {
        public DateTime CreatedAt { get; set; }
        public DateTime? HeldUntil { get; set; }
        public int Used { get; set; }
        public DateTime? OldestUsed { get; set; }
        public int Waiting { get; set; }
        public DateTime? OldestWaitingEnds { get; set; }
        public DateTime Now { get; set; }
    }
}
