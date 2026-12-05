using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.Interfaces.Friends;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Friends;

// The pair state of the caller with many people in ONE statement: unnest(@ids) + one PK probe + two LATERAL reads of the
// newest pair rows (ix on PairLowId, PairHighId). A block either way reads "none" (no leak of who blocked whom).
public sealed class FriendRelationReader(ApplicationDbContext db) : IFriendRelationReader
{
    public const int MaxIds = 100;

    internal static readonly string ManySql = $"""
        SELECT ids.id AS "UserId",
               EXISTS (SELECT 1 FROM "UserBlocks" ub
                       WHERE (ub."BlockerId" = @me AND ub."BlockedId" = ids.id) OR (ub."BlockerId" = ids.id AND ub."BlockedId" = @me)) AS "Blocked",
               {FriendSql.AreFriends("@me", "ids.\"id\"")} AS "AreFriends",
               r."Id" AS "ReqId", r."Status" AS "ReqStatus", r."CreatedAt" AS "ReqCreatedAt", r."ExpiresAt" AS "ReqExpiresAt",
               r."BlockedSender" AS "ReqBlockedSender", p."Id" AS "TheirPendingId", now() AS "Now"
        FROM (SELECT DISTINCT x AS id FROM unnest(@ids) AS x) ids
        LEFT JOIN LATERAL (
          SELECT q."Id", q."Status", q."CreatedAt", q."ExpiresAt", q."BlockedSender" FROM {FriendSql.FriendRequests} q
          WHERE q."PairLowId" = LEAST(@me, ids.id) AND q."PairHighId" = GREATEST(@me, ids.id) AND q."FromUserId" = @me
          ORDER BY q."CreatedAt" DESC LIMIT 1) r ON TRUE
        LEFT JOIN LATERAL (
          SELECT y."Id" FROM {FriendSql.FriendRequests} y
          WHERE y."PairLowId" = LEAST(@me, ids.id) AND y."PairHighId" = GREATEST(@me, ids.id) AND y."FromUserId" = ids.id
            AND y."Status" = '{FriendRequestStatuses.Pending}' AND y."ExpiresAt" > now()
          LIMIT 1) p ON TRUE
        """;

    public async Task<IReadOnlyDictionary<Guid, FriendStateDto>> ForManyAsync(Guid me, IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
    {
        var answer = new Dictionary<Guid, FriendStateDto>();
        var ids = userIds.Distinct().ToArray();
        if (ids.Length == 0) return answer;
        if (ids.Length > MaxIds) throw new ArgumentOutOfRangeException(nameof(userIds), "At most 100 ids per call.");
        var rows = await db.Database.SqlQueryRaw<Row>(ManySql, FriendDb.Uuid("me", me), FriendDb.Uuids("ids", ids)).ToListAsync(ct);
        foreach (var r in rows) answer[r.UserId] = Map(me, r);
        foreach (var id in ids) answer.TryAdd(id, new FriendStateDto { State = id == me ? FriendStates.Self : FriendStates.None });
        return answer;
    }

    internal static FriendStateDto Map(Guid me, Row r)
    {
        if (r.UserId == me) return new FriendStateDto { State = FriendStates.Self };
        if (r.Blocked) return new FriendStateDto { State = FriendStates.None };
        var now = DateTime.SpecifyKind(r.Now, DateTimeKind.Utc);
        var mine = r.ReqId is { } id
            ? new FriendRequestFacts(id, me, r.ReqStatus!, r.ReqCreatedAt!.Value, r.ReqExpiresAt!.Value, r.ReqBlockedSender ?? false)
            : null;
        var rel = FriendRules.Relation(me, r.UserId, r.AreFriends, mine, r.TheirPendingId, now);
        return new FriendStateDto
        {
            State = rel.State, RequestId = rel.RequestId,
            AvailableAt = rel.AvailableAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
            RetryAfterSeconds = rel.AvailableAt is { } until ? RentNearBy.Core.Models.RateLimitRetry.Seconds(until, now) : null,
        };
    }

    internal sealed class Row
    {
        public Guid UserId { get; set; }
        public bool Blocked { get; set; }
        public bool AreFriends { get; set; }
        public Guid? ReqId { get; set; }
        public string? ReqStatus { get; set; }
        public DateTime? ReqCreatedAt { get; set; }
        public DateTime? ReqExpiresAt { get; set; }
        public bool? ReqBlockedSender { get; set; }
        public Guid? TheirPendingId { get; set; }
        public DateTime Now { get; set; }
    }
}
