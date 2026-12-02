using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Infrastructure.Services.Outings;

// Nightly 03:20 IST, read only: Trips.MemberCount against the Joined rows, keyset over the active outings in batches. A drift
// logs 7201 (Critical) with ids only and is NEVER fixed here: only IOutingSeats writes the counter. Job pool + advisory lock.
public sealed class OutingSeatAuditJob(IJobDb jobDb, OutingMetrics metrics, TimeProvider clock, ILogger<OutingSeatAuditJob> logger) : BackgroundService
{
    public const string LockName = "outings.seat_audit";
    public const int RunHourIst = 3;
    public const int RunMinuteIst = 20;
    public const int Batch = 2000;
    public const int DriftIdsLogged = 50;
    public static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    public static readonly string BatchSql = $"""
        SELECT t."Id", t."MemberCount",
               (SELECT count(*) FROM "TripMembers" m WHERE m."TripId" = t."Id" AND m."Status" = '{TripMemberStatuses.Joined}')::int AS "Joined"
        FROM "Trips" t
        WHERE t."State" = '{OutingStates.Active}' AND t."Id" > @after
        ORDER BY t."Id" LIMIT @take
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var wait = NextRunUtc(now) - now;
            try
            {
                await Task.Delay(wait, clock, stoppingToken);
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "outings.seat_audit.failed");
            }
        }
    }

    public static DateTime NextRunUtc(DateTime nowUtc)
    {
        var today = IstTime.TodayIst(nowUtc);
        var at = IstTime.AtUtc(today, RunHourIst, RunMinuteIst);
        return at > nowUtc ? at : IstTime.AtUtc(today.AddDays(1), RunHourIst, RunMinuteIst);
    }

    // Returns the drifted outing count, or null when another instance holds the lock.
    public async Task<int?> RunOnceAsync(CancellationToken ct)
    {
        await using var db = jobDb.Create();
        await using var held = await PgAdvisoryLock.TryAcquireAsync(jobDb, LockName, ct);
        if (held is null) return null;
        var drifted = new List<Guid>();
        var after = Guid.Empty;
        while (true)
        {
            var rows = await db.Database.SqlQueryRaw<AuditRow>(BatchSql,
                new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = after },
                new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = Batch }).ToListAsync(ct);
            drifted.AddRange(rows.Where(r => r.MemberCount != r.Joined).Select(r => r.Id));
            if (rows.Count < Batch) break;
            after = rows[^1].Id;
            await Task.Delay(Pause, clock, ct);
        }
        if (drifted.Count > 0)
            logger.LogCritical(OutingMetrics.SeatDrift, "plans.seats.drift {Count} {TripIds}", drifted.Count, drifted.Take(DriftIdsLogged).ToArray());
        metrics.SeatAudit(drifted.Count, clock.GetUtcNow().UtcDateTime);
        return drifted.Count;
    }

    private sealed class AuditRow
    {
        public Guid Id { get; set; }
        public short MemberCount { get; set; }
        public int Joined { get; set; }
    }
}
