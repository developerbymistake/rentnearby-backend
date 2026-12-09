using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Infrastructure.Services.FacePhotos;

// The face side of CloudinaryDeletions: the row first, the inline delete after, the sweeper for what failed. Logs hold row ids only, never a path.
// The store is resolved when first needed, so a process without the face keys can still enqueue and still delete accounts.
public sealed class FaceDeletionQueue(ApplicationDbContext db, IServiceProvider services, ILogger<FaceDeletionQueue> logger)
{
    public const string FailLog = "face.deletion.retry {Id}";

    public static async Task<IReadOnlyList<DeletionRow>> EnqueueUserAssetsAsync(ApplicationDbContext db, Guid userId, CancellationToken ct = default)
        => await db.Database.SqlQueryRaw<DeletionRow>(FaceCheckSql.EnqueueUserFaceAssetsSql,
                new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = userId },
                new NpgsqlParameter("delay", NpgsqlDbType.Integer) { Value = CloudinaryDeletionQueue.FirstSweepDelaySeconds })
            .ToListAsync(ct);

    public async Task<IReadOnlyList<DeletionRow>> EnqueueAsync(IReadOnlyCollection<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0) return [];
        return await db.Database.SqlQueryRaw<DeletionRow>(CloudinaryDeletionQueue.EnqueueSql,
                new NpgsqlParameter("type", NpgsqlDbType.Varchar) { Value = CloudinaryDeliveryTypes.Authenticated },
                new NpgsqlParameter("account", NpgsqlDbType.Varchar) { Value = CloudinaryAccounts.Face },
                new NpgsqlParameter("delay", NpgsqlDbType.Integer) { Value = CloudinaryDeletionQueue.FirstSweepDelaySeconds },
                new NpgsqlParameter("paths", NpgsqlDbType.Array | NpgsqlDbType.Varchar) { Value = paths.ToArray() })
            .ToListAsync(ct);
    }

    public async Task RunNowAsync(IReadOnlyList<DeletionRow> rows, CancellationToken ct = default)
    {
        if (rows.Count == 0) return;
        IFacePhotoStore store;
        try
        {
            store = services.GetRequiredService<IFacePhotoStore>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "face.deletion.store unavailable, {Count} rows left for the sweeper", rows.Count);
            return;
        }
        var done = new List<long>(rows.Count);
        foreach (var row in rows)
        {
            try
            {
                await store.DeleteAsync(row.Path, ct);
                done.Add(row.Id);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, FailLog, row.Id);
            }
        }
        if (done.Count == 0) return;
        try
        {
            await db.Database.ExecuteSqlRawAsync(CloudinaryDeletionQueue.MarkDoneSql,
                [new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = done.ToArray() }], ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "face.deletion.mark {Count}", done.Count);
        }
    }

    public async Task DiscardAsync(IReadOnlyCollection<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0) return;
        try
        {
            await RunNowAsync(await EnqueueAsync(paths, ct), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "face.deletion.enqueue {Count}", paths.Count);
        }
    }
}
