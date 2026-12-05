using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Friends;

// POST /friends/find: one statement for every answer (same-response rule: unknown, blocked and not-a-seeker read alike).
public sealed class FriendFindService(ApplicationDbContext db, PlusPlans plusPlans)
{
    internal static readonly string FindSql = $"""
        SELECT {FriendDb.PersonColumns("u", "pr")},
               {FriendSql.AreFriends("@me", "u.\"Id\"")} AS "AreFriends", u."Username",
               r."Id" AS "ReqId", r."Status" AS "ReqStatus", r."CreatedAt" AS "ReqCreatedAt", r."ExpiresAt" AS "ReqExpiresAt",
               r."BlockedSender" AS "ReqBlockedSender", p."Id" AS "TheirPendingId", now() AS "Now"
        FROM "Users" u
        LEFT JOIN "UserProfiles" pr ON pr."UserId" = u."Id"
        LEFT JOIN LATERAL (
          SELECT x."Id", x."Status", x."CreatedAt", x."ExpiresAt", x."BlockedSender"
          FROM {FriendSql.FriendRequests} x
          WHERE x."PairLowId" = LEAST(@me, u."Id") AND x."PairHighId" = GREATEST(@me, u."Id") AND x."FromUserId" = @me
          ORDER BY x."CreatedAt" DESC LIMIT 1) r ON TRUE
        LEFT JOIN LATERAL (
          SELECT y."Id"
          FROM {FriendSql.FriendRequests} y
          WHERE y."PairLowId" = LEAST(@me, u."Id") AND y."PairHighId" = GREATEST(@me, u."Id") AND y."FromUserId" = u."Id"
            AND y."Status" = '{FriendRequestStatuses.Pending}' AND y."ExpiresAt" > now()
          LIMIT 1) p ON TRUE
        WHERE u."Username" = @username AND u."IsActive" AND u."RoleId" = {TravellerOnly.SeekerRoleSql}
          AND NOT EXISTS (SELECT 1 FROM "UserBlocks" ub
                          WHERE (ub."BlockerId" = @me AND ub."BlockedId" = u."Id") OR (ub."BlockerId" = u."Id" AND ub."BlockedId" = @me))
        """;

    public async Task<FindFriendResponse> FindAsync(Guid callerId, string? query, CancellationToken ct = default)
    {
        var username = FriendRules.NormalizeFind(query) ?? FriendRules.ImpossibleUsername;
        var rows = await db.Database.SqlQueryRaw<FindRow>(FindSql, FriendDb.Uuid("me", callerId), FriendDb.Text("username", username),
            await plusPlans.ParameterAsync()).ToListAsync(ct);
        if (rows.Count == 0) return new FindFriendResponse { Found = false };
        var r = rows[0];
        var now = DateTime.SpecifyKind(r.Now, DateTimeKind.Utc);
        var mine = r.ReqId is { } id
            ? new FriendRequestFacts(id, callerId, r.ReqStatus!, r.ReqCreatedAt!.Value, r.ReqExpiresAt!.Value, r.ReqBlockedSender ?? false)
            : null;
        var relation = FriendRules.Relation(callerId, r.UserId, r.AreFriends, mine, r.TheirPendingId, now);
        return new FindFriendResponse
        {
            Found = true,
            Person = new FoundPersonDto
            {
                // The caller typed the username: it is no secret to him.
                Person = FriendDb.Person(r, IstTime.TodayIst(now), r.Username),
                Friend = new FriendStateDto
                {
                    State = relation.State, RequestId = relation.RequestId, AvailableAt = relation.AvailableAt,
                    RetryAfterSeconds = relation.AvailableAt is { } until ? RentNearBy.Core.Models.RateLimitRetry.Seconds(until, now) : null,
                },
            },
        };
    }

    private sealed class FindRow : IPersonColumns
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
        public short? BirthYear { get; set; }
        public short? BirthMonth { get; set; }
        public string? HomeCity { get; set; }
        public DateOnly? LastActiveDate { get; set; }
        public bool Plus { get; set; }
        public bool AreFriends { get; set; }
        public string? Username { get; set; }
        public Guid? ReqId { get; set; }
        public string? ReqStatus { get; set; }
        public DateTime? ReqCreatedAt { get; set; }
        public DateTime? ReqExpiresAt { get; set; }
        public bool? ReqBlockedSender { get; set; }
        public Guid? TheirPendingId { get; set; }
        public DateTime Now { get; set; }
    }
}
