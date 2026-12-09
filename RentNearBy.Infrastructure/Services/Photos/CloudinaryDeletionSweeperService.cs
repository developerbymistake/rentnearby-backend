using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Photos;

public class CloudinaryDeletionSweeperService(IServiceScopeFactory scopes, ILogger<CloudinaryDeletionSweeperService> logger) : BackgroundService
{
    public const int BatchSize = 50;
    public const int MaxBatchesPerTick = 5;
    public const int MaxAttempts = 10;
    public const int LeaseSeconds = 300;
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);
    private const int BackoffBaseSeconds = 60;
    private const int BackoffCapSeconds = 6 * 3600;
    private const int ErrorMax = 300;

    public const string ClaimSql = $"""
        WITH due AS (
            SELECT "Id" FROM "CloudinaryDeletions"
            WHERE "DoneAt" IS NULL AND "Account" = '{CloudinaryAccounts.Main}' AND "DeliveryType" = '{CloudinaryDeliveryTypes.Upload}'
              AND "Attempts" < @maxAttempts AND "NextAttemptAt" <= now()
            ORDER BY "NextAttemptAt" LIMIT @batch FOR UPDATE SKIP LOCKED)
        UPDATE "CloudinaryDeletions" d SET "Attempts" = d."Attempts" + 1, "NextAttemptAt" = now() + (@lease * interval '1 second')
        FROM due WHERE d."Id" = due."Id"
        RETURNING d."Id", d."Path", d."Attempts"
        """;

    public const string FailSql = """
        UPDATE "CloudinaryDeletions" SET "NextAttemptAt" = now() + (@delay * interval '1 second'), "LastError" = @error WHERE "Id" = @id
        """;

    // Out of attempts: the row is closed (DoneAt) with the last error kept, so the 30-day receipt rule removes it; the error log has the path.
    public const string GiveUpSql = """
        UPDATE "CloudinaryDeletions" SET "DoneAt" = now(), "LastError" = @error WHERE "Id" = @id AND "DoneAt" IS NULL
        """;

    // A row claimed for its last attempt whose worker died before the result: the lease ran out with attempts used up. Close it so every row ends with a DoneAt.
    public const string CloseExpiredSql = $"""
        UPDATE "CloudinaryDeletions" SET "DoneAt" = now(), "LastError" = 'lease expired'
        WHERE "DoneAt" IS NULL AND "Account" = '{CloudinaryAccounts.Main}' AND "DeliveryType" = '{CloudinaryDeliveryTypes.Upload}'
          AND "Attempts" >= @maxAttempts AND "NextAttemptAt" <= now()
        RETURNING "Id", "Path"
        """;

    public static int BackoffSeconds(int attempts)
    {
        var step = Math.Clamp(attempts, 1, 20) - 1;
        return (int)Math.Min((long)BackoffBaseSeconds << step, BackoffCapSeconds);
    }

    public static string TrimError(string? message)
        => string.IsNullOrEmpty(message) ? "error" : message.Length <= ErrorMax ? message : message[..ErrorMax];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
            using var timer = new PeriodicTimer(Tick);
            do await SweepAsync(stoppingToken);
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal static bool IsFailure(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested;

    internal async Task SweepAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var photos = scope.ServiceProvider.GetRequiredService<IPhotoService>();
            foreach (var lost in await db.Database.SqlQueryRaw<ExpiredRow>(CloseExpiredSql,
                         new NpgsqlParameter("maxAttempts", NpgsqlDbType.Integer) { Value = MaxAttempts }).ToListAsync(ct))
                logger.LogError("Cloudinary deletion {Id} ended without a result after {Attempts} attempts; the file {Path} is orphaned", lost.Id, MaxAttempts, lost.Path);
            for (var batch = 0; batch < MaxBatchesPerTick; batch++)
            {
                var claimed = await db.Database.SqlQueryRaw<ClaimedRow>(ClaimSql,
                        new NpgsqlParameter("maxAttempts", NpgsqlDbType.Integer) { Value = MaxAttempts },
                        new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = BatchSize },
                        new NpgsqlParameter("lease", NpgsqlDbType.Integer) { Value = LeaseSeconds })
                    .ToListAsync(ct);
                if (claimed.Count == 0) return;
                var done = new List<long>(claimed.Count);
                foreach (var row in claimed)
                {
                    try
                    {
                        await photos.DeletePhotoAsync(row.Path);
                        done.Add(row.Id);
                    }
                    catch (Exception ex) when (IsFailure(ex, ct))
                    {
                        logger.LogWarning(ex, PhotoCleanupLog.OrphanLog, row.Path);
                        var gaveUp = row.Attempts >= MaxAttempts;
                        if (gaveUp) logger.LogError("Cloudinary deletion {Id} gave up after {Attempts} attempts; the file {Path} is orphaned", row.Id, row.Attempts, row.Path);
                        var error = new NpgsqlParameter("error", NpgsqlDbType.Varchar) { Value = TrimError(ex.Message) };
                        var id = new NpgsqlParameter("id", NpgsqlDbType.Bigint) { Value = row.Id };
                        if (gaveUp) await db.Database.ExecuteSqlRawAsync(GiveUpSql, [error, id], ct);
                        else await db.Database.ExecuteSqlRawAsync(FailSql,
                            [new NpgsqlParameter("delay", NpgsqlDbType.Integer) { Value = BackoffSeconds(row.Attempts) }, error, id], ct);
                    }
                }
                if (done.Count > 0)
                    await db.Database.ExecuteSqlRawAsync(CloudinaryDeletionQueue.MarkDoneSql,
                        [new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = done.ToArray() }], ct);
                if (claimed.Count < BatchSize) return;
            }
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            logger.LogError(ex, "CloudinaryDeletionSweeperService sweep failed");
        }
    }

    private sealed class ExpiredRow
    {
        public long Id { get; set; }
        public string Path { get; set; } = string.Empty;
    }

    private sealed class ClaimedRow
    {
        public long Id { get; set; }
        public string Path { get; set; } = string.Empty;
        public int Attempts { get; set; }
    }
}
