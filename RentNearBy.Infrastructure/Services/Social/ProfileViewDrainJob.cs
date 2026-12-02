using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services.Social;

public sealed record ProfileViewItem(Guid ViewedId, Guid ViewerId, DateOnly Day, DateTime AtUtc);

// Every 30 s, one instance (advisory lock on the job pool): pops up to 5,000 queued views and writes them with ONE unnest INSERT
// (self, unknown users and blocks either way dropped; one row per viewer, viewed and IST day) and ONE upsert of the day counts,
// which also returns the Plus receivers of the coalesced daily push. A failed write puts the items back.
public sealed class ProfileViewDrainJob(
    IServiceScopeFactory scopes, IJobDb jobs, RedisGuarded redis, TimeProvider clock, ILogger<ProfileViewDrainJob> logger) : BackgroundService
{
    public const string LockName = "profile-view-drain";
    public const int BatchMax = 5000;
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    internal const string InsertSql = """
        INSERT INTO "ProfileViews" ("ViewedUserId", "ViewDate", "ViewerUserId", "CreatedAt")
        SELECT DISTINCT ON (v.viewed, v.day, v.viewer) v.viewed, v.day, v.viewer, v.at
        FROM unnest(@viewed, @day, @viewer, @at) AS v(viewed, day, viewer, at)
        JOIN "Users" a ON a."Id" = v.viewed
        JOIN "Users" b ON b."Id" = v.viewer
        WHERE v.viewed <> v.viewer
          AND NOT EXISTS (SELECT 1 FROM "UserBlocks" ub
                          WHERE (ub."BlockerId" = v.viewed AND ub."BlockedId" = v.viewer) OR (ub."BlockerId" = v.viewer AND ub."BlockedId" = v.viewed))
        ORDER BY v.viewed, v.day, v.viewer, v.at
        ON CONFLICT DO NOTHING
        RETURNING "ViewedUserId", "ViewDate"
        """;

    // Plus receivers: the feature switch SeekerProfileViews is a Plus one; payment OFF = every seeker has it (@all).
    internal static readonly string DaysSql = $"""
        WITH up AS (
          INSERT INTO "ProfileViewDays" ("ViewedUserId", "Day", "Count")
          SELECT x.v, x.d, count(*)::int FROM unnest(@viewed, @day) AS x(v, d) GROUP BY x.v, x.d
          ON CONFLICT ("ViewedUserId", "Day") DO UPDATE SET "Count" = "ProfileViewDays"."Count" + EXCLUDED."Count"
          RETURNING "ViewedUserId", "Day")
        SELECT up."ViewedUserId", up."Day"
        FROM up JOIN "UserProfiles" p ON p."UserId" = up."ViewedUserId"
        WHERE p."NotifyProfileViews" AND (@all OR {ActiveLines.PlusEntitledSql("up.\"ViewedUserId\"")})
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Every, clock);
            while (await timer.WaitForNextTickAsync(stoppingToken)) // batch-loop: the 30 s timer, one tick = one drained batch
                await TickAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task<int> TickAsync(CancellationToken ct)
    {
        try
        {
            await using var gate = await PgAdvisoryLock.TryAcquireAsync(jobs, LockName, ct);
            if (gate is null) return 0;
            return await DrainOnceAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "profileview.drain tick failed");
            return 0;
        }
    }

    // One batch under the lock: pop, write, or put the batch back when the write fails.
    internal async Task<int> DrainOnceAsync(CancellationToken ct)
    {
        var raw = await PopBatchAsync(redis);
        if (raw.Length == 0) return 0;
        var items = Parse(raw);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await WriteAsync(scope.ServiceProvider, items, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Put the batch back so a database blip loses nothing; the day marks keep it from doubling.
            await redis.TryAsync(db => db.ListRightPushAsync(ProfileViewKeys.Queue, raw), 0L);
            logger.LogWarning(ex, "profileview.drain_failed {Count}", raw.Length);
            return 0;
        }
    }

    // LPOP with a count answers nil (null in StackExchange.Redis) when the queue key does not exist, i.e. an empty queue.
    internal static async Task<RedisValue[]> PopBatchAsync(RedisGuarded redis)
        => await redis.TryAsync(db => db.ListLeftPopAsync(ProfileViewKeys.Queue, BatchMax), Array.Empty<RedisValue>())
           ?? Array.Empty<RedisValue>();

    public static IReadOnlyList<ProfileViewItem> Parse(IEnumerable<RedisValue> raw)
    {
        var list = new List<ProfileViewItem>();
        foreach (var v in raw) // batch-loop: in-memory parse of one popped batch
            if (ProfileViewKeys.TryParse(v.ToString(), out var viewed, out var viewer, out var day, out var at))
                list.Add(new ProfileViewItem(viewed, viewer, day, at));
        return list;
    }

    // Statement 1 = the views, statement 2 = the day counts (+ the push receivers). Then the outbox rows of the pushes.
    public static async Task<int> WriteAsync(IServiceProvider services, IReadOnlyList<ProfileViewItem> items, CancellationToken ct)
    {
        if (items.Count == 0) return 0;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var notices = services.GetRequiredService<INoticeWriter>();
        var payment = await services.GetRequiredService<IPaymentFeatureReader>().GetAsync();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var inserted = await db.Database.SqlQueryRaw<InsertedRow>(InsertSql,
            Uuids("viewed", items.Select(i => i.ViewedId)), Dates("day", items.Select(i => i.Day)),
            Uuids("viewer", items.Select(i => i.ViewerId)),
            new NpgsqlParameter("at", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = items.Select(i => i.AtUtc).ToArray() })
            .ToListAsync(ct);
        if (inserted.Count == 0)
        {
            await tx.CommitAsync(ct);
            return 0;
        }
        var receivers = await db.Database.SqlQueryRaw<ReceiverRow>(DaysSql,
            Uuids("viewed", inserted.Select(i => i.ViewedUserId)), Dates("day", inserted.Select(i => i.ViewDate)),
            new NpgsqlParameter("all", NpgsqlDbType.Boolean) { Value = !payment.Enabled }).ToListAsync(ct);
        if (receivers.Count > 0)
            await notices.PushAsync(receivers.Select(r => FriendPushCopy.ProfileViewed(r.ViewedUserId, r.Day)).ToList(), ct);
        await tx.CommitAsync(ct);
        if (receivers.Count > 0) notices.Wake();
        return inserted.Count;
    }

    private static NpgsqlParameter Uuids(string name, IEnumerable<Guid> values)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = values.ToArray() };

    private static NpgsqlParameter Dates(string name, IEnumerable<DateOnly> values)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Date) { Value = values.ToArray() };

    private sealed class InsertedRow
    {
        public Guid ViewedUserId { get; set; }
        public DateOnly ViewDate { get; set; }
    }

    private sealed class ReceiverRow
    {
        public Guid ViewedUserId { get; set; }
        public DateOnly Day { get; set; }
    }
}
