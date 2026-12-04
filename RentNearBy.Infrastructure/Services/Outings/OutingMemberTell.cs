using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Outings;

// The one "the owner changed the plan" notice of the Joined members (edit of an event, dates and people, places and days).
// ONE coalesced PlanUpdated per member (push key per 15 min, 10 min delay, setting NotifyPlanUpdates); the notice row always.
// Call it inside the change's transaction and wake the writer after the commit. A fixed number of statements.
public static class OutingMemberTell
{
    public static readonly string MembersToTellSql = $"""
        SELECT m."UserId", COALESCE(p."NotifyPlanUpdates", true) AS "Push"
        FROM "TripMembers" m
        LEFT JOIN "UserProfiles" p ON p."UserId" = m."UserId"
        WHERE m."TripId" = @trip AND m."Status" = '{TripMemberStatuses.Joined}'
        """;

    public static async Task TellAsync(
        ApplicationDbContext db, INoticeWriter notices, Guid ownerId, Guid tripId, string kind, DateTime now, CancellationToken ct)
    {
        var members = await db.Database.SqlQueryRaw<MemberToTell>(MembersToTellSql,
            new NpgsqlParameter("trip", NpgsqlDbType.Uuid) { Value = tripId }).ToListAsync(ct);
        if (members.Count == 0) return;
        var ownerName = await db.Users.AsNoTracking().Where(u => u.Id == ownerId).Select(u => u.Name).FirstOrDefaultAsync(ct);
        await notices.UpsertAsync(members.Select(m => new NoticeUpsert(m.UserId, NoticeKinds.PlanUpdated, tripId, ownerId)).ToList(), ct);
        var pushes = members.Where(m => m.Push).Select(m => OutingPushCopy.Updated(m.UserId, tripId, kind, ownerName, now)).ToList();
        if (pushes.Count > 0) await notices.PushAsync(pushes, ct);
    }

    private sealed class MemberToTell
    {
        public Guid UserId { get; set; }
        public bool Push { get; set; }
    }
}
