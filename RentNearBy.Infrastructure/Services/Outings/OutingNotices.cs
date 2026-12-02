using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Outings;

// IOutingNotices: when a person may no longer see an outing (removed, blocked, left, hidden, deleted), his notices about it go in
// the caller's transaction, ONE statement: every outing kind and the expense rows (NoticeKinds.GoneOnRemove) that would show him
// a live expense title. The notice that tells him what happened (MemberRemoved, PlanDeleted, PlanHidden) stays; it holds ids
// only and the reader shows it with tripTitle null. Payment rows stay: a former traveller still settles.
public sealed class OutingNotices(ApplicationDbContext db) : IOutingNotices
{
    internal static readonly IReadOnlyList<string> KeptKinds = [NoticeKinds.MemberRemoved, NoticeKinds.PlanDeleted, NoticeKinds.PlanHidden];

    internal static readonly string[] GoneKinds = NoticeKinds.Outing.Concat(NoticeKinds.GoneOnRemove).Distinct().Where(k => !KeptKinds.Contains(k)).ToArray();

    // JoinRequest rows key on the request id; their outing is RefId.
    internal static readonly string NeutraliseSql = $"""
        DELETE FROM "UserNotices" n
        WHERE (@user::uuid IS NULL OR n."UserId" = @user)
          AND ((n."TripId" = ANY(@trips) AND n."Kind" = ANY(@kinds))
               OR (n."Kind" = '{NoticeKinds.JoinRequest}' AND n."RefId" = ANY(@trips)))
        """;

    public Task NeutraliseAsync(Guid? userId, Guid tripId, CancellationToken ct = default) => NeutraliseEachAsync(userId, [tripId], ct);

    public Task NeutraliseEachAsync(Guid? userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("IOutingNotices needs the caller's open transaction.");
        if (tripIds.Count == 0) return Task.CompletedTask;
        return db.Database.ExecuteSqlRawAsync(NeutraliseSql,
        [
            new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = (object?)userId ?? DBNull.Value },
            new NpgsqlParameter("trips", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = tripIds.ToArray() },
            new NpgsqlParameter("kinds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = GoneKinds },
        ], ct);
    }
}
