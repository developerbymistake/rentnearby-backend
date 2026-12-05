using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Owner.Be4;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

// 08:00 IST: one "how many viewed you yesterday" notice and push per viewed traveller, nothing when nobody viewed. A start
// after the window sends nothing that day.
public sealed class ProfileViewsDailyJob(
    ApplicationDbContext db, NoticeWriter notices, TimeProvider clock, ILogger<ProfileViewsDailyJob> logger) : IBuddyFeatureJob
{
    public static readonly TimeOnly SendAtIst = new(8, 0);
    public static readonly TimeOnly SendUntilIst = new(12, 0);

    public string Name => "profile-views-daily";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public TimeOnly? DailyAtIst => SendAtIst;

    // Keyset over ix_profileviewdays_day (Day, ViewedUserId).
    internal static readonly string PageSql = $"""
        SELECT d."ViewedUserId" AS "UserId", d."Count" AS "Amount"
        FROM "ProfileViewDays" d
        JOIN "Users" u ON u."Id" = d."ViewedUserId" AND {ActiveSeeker("u")}
        JOIN "UserProfiles" p ON p."UserId" = d."ViewedUserId" AND p."NotifyProfileViews"
        WHERE d."Day" = @day AND d."Count" > 0 AND d."ViewedUserId" > @after AND {OwnerJobSql.HasValidToken("p")}
        ORDER BY d."ViewedUserId"
        LIMIT @take
        """;

    internal static bool MaySend(DateTime nowUtc)
    {
        var t = IstTime.TimeOfDayIst(nowUtc);
        return t >= SendAtIst.ToTimeSpan() && t < SendUntilIst.ToTimeSpan();
    }

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (!MaySend(now)) return 0;
        var today = IstTime.TodayIst(now);
        var yesterday = today.AddDays(-1);
        return await NudgeBatches.RunAsync(db, notices, logger, now, IstTime.AtUtc(today, SendAtIst.Hour), NoticeKinds.ProfileViewsDaily,
            (after, c) => db.Database.SqlQueryRaw<NudgeRow>(PageSql, Date("day", yesterday), Uuid("after", after),
                Int("take", NudgeBatches.Size)).ToListAsync(c),
            (user, count) => NudgePushCopy.ProfileViews(user, count, today), ct);
    }
}

public sealed class NudgeRow
{
    public Guid UserId { get; set; }
    public int Amount { get; set; }
}

// The shared send of the count nudges. Per page ONE transaction: the conditional notice upsert (one row per user and kind) and
// the outbox rows of exactly the rows it wrote. A user already served since notBefore is not written again, so a restart, a
// retry or a second instance sends nothing twice; the outbox key is the last guard.
internal static class NudgeBatches
{
    public const int Size = 1000;

    public static async Task<int> RunAsync(
        ApplicationDbContext db, NoticeWriter notices, ILogger logger, DateTime nowUtc, DateTime notBeforeUtc, string kind,
        Func<Guid, CancellationToken, Task<List<NudgeRow>>> page, Func<Guid, int, PushSpec> push, CancellationToken ct)
    {
        var endOfDay = IstTime.IstMidnightUtc(IstTime.TodayIst(nowUtc).AddDays(1));
        var after = Guid.Empty;
        var sent = 0;
        List<NudgeRow> rows;
        do // batch-loop
        {
            rows = await page(after, ct); // batch-loop
            if (rows.Count == 0) break;
            after = rows[^1].UserId;
            var batch = rows;
            sent += await PgRetry.OnceAsync(db, async c => // batch-loop: one transaction per page
            {
                await using var tx = await db.Database.BeginTransactionAsync(c);
                var written = await notices.UpsertManyIfOlderAsync(
                    batch.Select(r => new NoticeUpsert(r.UserId, kind, NoticeKinds.NoTrip, null, null, r.Amount)).ToList(), notBeforeUtc, c);
                var served = written.Select(w => w.UserId).ToHashSet();
                var targets = batch.Where(r => served.Contains(r.UserId)).ToList();
                await notices.PushAsync(targets.Select((r, i) =>
                {
                    var delay = OutingPushKeys.Paced(nowUtc, i, targets.Count) - nowUtc;
                    return push(r.UserId, r.Amount) with { Delay = delay, Expires = endOfDay - nowUtc - delay };
                }).ToList(), c);
                await tx.CommitAsync(c);
                return targets.Count;
            }, ct, logger);
        } while (rows.Count == Size && !ct.IsCancellationRequested);
        if (sent > 0) notices.Wake();
        return sent;
    }
}
