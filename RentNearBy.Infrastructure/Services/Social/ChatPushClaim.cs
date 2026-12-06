using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

// The one writer of a chat push: whoever writes it takes the message's pending marker in the SAME statement, so a marker can never
// outlive its push and a push can never be written twice for one message (inline path, sweep, two instances).
public interface IChatPushClaim
{
    // true = this call took the marker and wrote the pushes; false = the marker was already taken (or never existed): nothing written.
    Task<bool> ClaimAndPushAsync(Guid roomId, long seq, IReadOnlyCollection<PushSpec> pushes, CancellationToken ct);
}

internal sealed class DbChatPushClaim(ApplicationDbContext db) : IChatPushClaim
{
    // Data-modifying CTEs always run to completion; the insert reads `claimed`, so the pushes exist only when this statement deleted the
    // marker. A concurrent claim blocks on the row lock and then finds no row. One statement = one atomic unit for all receivers.
    internal const string ClaimPushSql = """
        WITH claimed AS (
          DELETE FROM "ChatPushPending" WHERE "RoomId" = @room AND "Seq" = @seq RETURNING 1),
        ins AS (
          INSERT INTO "OutboxMessages" ("Key", "Exchange", "RoutingKey", "Payload", "CreatedAt", "NextAttemptAt", "Attempts")
          SELECT u.key, @exchange, @routing, u.payload, now(), now() + make_interval(secs => u.delay), 0
          FROM unnest(@keys, @payloads, @delays) AS u(key, payload, delay)
          WHERE EXISTS (SELECT 1 FROM claimed)
          ON CONFLICT ("Key") DO NOTHING
          RETURNING 1)
        SELECT (SELECT count(*) FROM claimed)::int AS "Value"
        """;

    public async Task<bool> ClaimAndPushAsync(Guid roomId, long seq, IReadOnlyCollection<PushSpec> pushes, CancellationToken ct)
    {
        var rows = pushes.GroupBy(p => p.Key).Select(g => g.Last()).ToList();
        var ps = NoticeWriter.PushParams(rows).Append(Uuid("room", roomId)).Append(Long("seq", seq)).ToArray<object>();
        return (await db.Database.SqlQueryRaw<int>(ClaimPushSql, ps).ToListAsync(ct)).FirstOrDefault() > 0;
    }
}
