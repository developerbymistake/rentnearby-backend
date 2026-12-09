using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Infrastructure.Services.FacePhotos;

// Every minute: retries the face-account rows of CloudinaryDeletions (the main sweeper never claims them).
// Every 15 minutes: queues the frames still held by finished attempts. Logs hold row ids and counts only, never a path.
public class FaceCleanupService(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<FaceCleanupService> logger) : BackgroundService
{
    public const int BatchSize = 50;
    public const int MaxBatchesPerTick = 5;
    public const int FrameSweepEveryTicks = 15;
    public const int FrameGraceSeconds = 15 * 60;
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(45);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
            using var timer = new PeriodicTimer(Tick);
            var ticks = 0;
            do
            {
                if (FaceStoreConfig.IsConfigured(configuration))
                {
                    await SweepDeletionsAsync(stoppingToken);
                    if (ticks++ % FrameSweepEveryTicks == 0) await SweepFramesAsync(stoppingToken);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task SweepFramesAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var rows = await db.Database.SqlQueryRaw<int>(FaceCheckSql.SweepTerminalFramesSql,
                    new NpgsqlParameter("grace", NpgsqlDbType.Integer) { Value = FrameGraceSeconds },
                    new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = BatchSize * 4 })
                .ToListAsync(ct);
            var queued = rows.FirstOrDefault();
            if (queued > 0) logger.LogWarning("face.frames.leftover {Count}", queued);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "FaceCleanupService frame sweep failed");
        }
    }

    internal async Task SweepDeletionsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var store = scope.ServiceProvider.GetRequiredService<IFacePhotoStore>();
            var maxAttempts = new NpgsqlParameter("maxAttempts", NpgsqlDbType.Integer) { Value = CloudinaryDeletionSweeperService.MaxAttempts };
            foreach (var lost in await db.Database.SqlQueryRaw<long>(FaceCheckSql.CloseExpiredDeletionsSql, maxAttempts).ToListAsync(ct))
                logger.LogError("face.deletion.lost {Id}", lost);
            for (var batch = 0; batch < MaxBatchesPerTick; batch++)
            {
                var claimed = await db.Database.SqlQueryRaw<ClaimedRow>(FaceCheckSql.ClaimDeletionsSql,
                        new NpgsqlParameter("maxAttempts", NpgsqlDbType.Integer) { Value = CloudinaryDeletionSweeperService.MaxAttempts },
                        new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = BatchSize },
                        new NpgsqlParameter("lease", NpgsqlDbType.Integer) { Value = CloudinaryDeletionSweeperService.LeaseSeconds })
                    .ToListAsync(ct);
                if (claimed.Count == 0) return;
                var done = new List<long>(claimed.Count);
                foreach (var row in claimed)
                {
                    try
                    {
                        await store.DeleteAsync(row.Path, ct);
                        done.Add(row.Id);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, FaceDeletionQueue.FailLog, row.Id);
                        var gaveUp = row.Attempts >= CloudinaryDeletionSweeperService.MaxAttempts;
                        if (gaveUp) logger.LogError("face.deletion.gaveup {Id}", row.Id);
                        var error = new NpgsqlParameter("error", NpgsqlDbType.Varchar) { Value = CloudinaryDeletionSweeperService.TrimError(ex.Message) };
                        var id = new NpgsqlParameter("id", NpgsqlDbType.Bigint) { Value = row.Id };
                        if (gaveUp) await db.Database.ExecuteSqlRawAsync(CloudinaryDeletionSweeperService.GiveUpSql, [error, id], ct);
                        else await db.Database.ExecuteSqlRawAsync(CloudinaryDeletionSweeperService.FailSql,
                            [new NpgsqlParameter("delay", NpgsqlDbType.Integer) { Value = CloudinaryDeletionSweeperService.BackoffSeconds(row.Attempts) }, error, id], ct);
                    }
                }
                if (done.Count > 0)
                    await db.Database.ExecuteSqlRawAsync(CloudinaryDeletionQueue.MarkDoneSql,
                        [new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = done.ToArray() }], ct);
                if (claimed.Count < BatchSize) return;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "FaceCleanupService deletion sweep failed");
        }
    }

    private sealed class ClaimedRow
    {
        public long Id { get; set; }
        public string Path { get; set; } = string.Empty;
        public int Attempts { get; set; }
    }
}
