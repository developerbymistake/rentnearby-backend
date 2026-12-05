using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Owner.Be4;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Friends;

// Sunday 11:00 IST: one "N people are waiting" notice and push per traveller with pending friend requests, nothing when none.
public sealed class FriendRequestsWaitingJob(
    ApplicationDbContext db, NoticeWriter notices, TimeProvider clock, ILogger<FriendRequestsWaitingJob> logger) : IBuddyFeatureJob
{
    public static readonly TimeOnly SendAtIst = new(11, 0);
    public static readonly TimeOnly SendUntilIst = new(15, 0);

    public string Name => "friend-requests-waiting";

    public TimeSpan Interval => TimeSpan.FromDays(7);

    public TimeOnly? DailyAtIst => SendAtIst;

    // Keyset over ix_friendrequests_to_pending (ToUserId first).
    internal static readonly string PageSql = $"""
        SELECT r."ToUserId" AS "UserId", count(*)::int AS "Amount"
        FROM {FriendSql.FriendRequests} r
        JOIN "Users" s ON s."Id" = r."FromUserId" AND {ActiveSeeker("s")}
        JOIN "Users" u ON u."Id" = r."ToUserId" AND {ActiveSeeker("u")}
        JOIN "UserProfiles" p ON p."UserId" = r."ToUserId" AND p."NotifyFriends"
        WHERE r."Status" = '{FriendRequestStatuses.Pending}' AND r."ExpiresAt" > now() AND r."ToUserId" > @after
          AND NOT {BlockedEitherWay("r.\"ToUserId\"", "r.\"FromUserId\"")}
          AND {OwnerJobSql.HasValidToken("p")}
        GROUP BY r."ToUserId"
        ORDER BY r."ToUserId"
        LIMIT @take
        """;

    internal static bool MaySend(DateTime nowUtc)
    {
        var t = IstTime.TimeOfDayIst(nowUtc);
        return IstTime.TodayIst(nowUtc).DayOfWeek == DayOfWeek.Sunday && t >= SendAtIst.ToTimeSpan() && t < SendUntilIst.ToTimeSpan();
    }

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (!MaySend(now)) return 0;
        var today = IstTime.TodayIst(now);
        return await NudgeBatches.RunAsync(db, notices, logger, now, IstTime.AtUtc(today, SendAtIst.Hour), NoticeKinds.FriendReqWaiting,
            (after, c) => db.Database.SqlQueryRaw<NudgeRow>(PageSql, Uuid("after", after), Int("take", NudgeBatches.Size)).ToListAsync(c),
            (user, count) => NudgePushCopy.FriendsWaiting(user, count, today), ct);
    }
}
