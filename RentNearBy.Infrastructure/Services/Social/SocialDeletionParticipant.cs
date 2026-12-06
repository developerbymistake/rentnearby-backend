using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

// Account deletion: waiting join requests end Cancelled (owners' lists refresh), direct rooms go, snapshots keep the messages
// with the name replaced. Profiles, audit, friend rows, trip-room memberships and the rest go by the Users cascade.
public sealed class SocialDeletionParticipant(ApplicationDbContext db, IHubSessionRevoker? hubSessions = null) : IAccountDeletionParticipant
{
    public int Order => 25;

    private readonly List<Guid> _peers = [];

    private static readonly string JoinSql = $"""
        WITH r AS (
          UPDATE "TripJoinRequests" SET "Status" = '{JoinRequestStatuses.Cancelled}', "EndedAt" = now()
          WHERE "RequesterId" = @me AND "Status" = '{JoinRequestStatuses.Waiting}'
          RETURNING "Id")
        DELETE FROM "UserNotices" WHERE "Kind" = '{NoticeKinds.JoinRequest}' AND "TripId" IN (SELECT "Id" FROM r)
        """;

    internal static readonly string RoomsLowSql = $"""
        DELETE FROM "ChatRooms" WHERE "Kind" = '{ChatKinds.Direct}' AND "PairLowId" = @me
        RETURNING "PairHighId" AS "Value"
        """;

    internal static readonly string RoomsHighSql = $"""
        DELETE FROM "ChatRooms" WHERE "Kind" = '{ChatKinds.Direct}' AND "PairHighId" = @me
        RETURNING "PairLowId" AS "Value"
        """;

    private const string SnapshotsSql = """
        UPDATE "MessageSnapshots" s
        SET "MessagesJson" = (SELECT COALESCE(jsonb_agg(CASE WHEN e->>'senderId' = @me::text
                                                             THEN jsonb_set(e, '{{senderName}}','"Deleted account"'::jsonb)
                                                             ELSE e END ORDER BY ord), '[]'::jsonb)
                              FROM jsonb_array_elements(s."MessagesJson") WITH ORDINALITY AS x(e, ord))
        WHERE s."MessagesJson" @> jsonb_build_array(jsonb_build_object('senderId', @me::text))
        """;

    public Task<IReadOnlyList<AccountDeletionBlock>> CheckAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AccountDeletionBlock>>([]);

    public async Task OnDeletingAsync(Guid userId, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync(JoinSql, [Uuid("me", userId)], ct);
        _peers.AddRange(await db.Database.SqlQueryRaw<Guid>(RoomsLowSql, Uuid("me", userId)).ToListAsync(ct));
        _peers.AddRange(await db.Database.SqlQueryRaw<Guid>(RoomsHighSql, Uuid("me", userId)).ToListAsync(ct));
        await db.Database.ExecuteSqlRawAsync(SnapshotsSql, [Uuid("me", userId)], ct);
    }

    // His live chat sockets end after the deletion commits (contract 3.1); the peers of the deleted direct rooms lose that unread.
    public Task AfterCommitAsync(Guid userId, CancellationToken ct = default)
    {
        ChatUnreadCache.Invalidate(_peers.Distinct().ToList());
        _peers.Clear();
        return hubSessions is null ? Task.CompletedTask : hubSessions.RevokeAsync(userId, "accountDeleted");
    }
}
