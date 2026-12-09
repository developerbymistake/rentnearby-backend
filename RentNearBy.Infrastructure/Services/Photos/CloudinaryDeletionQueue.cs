using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Photos;

public sealed class DeletionRow
{
    public long Id { get; set; }
    public string Path { get; set; } = string.Empty;
}

public sealed class CloudinaryDeletionQueue(ApplicationDbContext db, IPhotoService photos, ILogger<CloudinaryDeletionQueue> logger)
{
    public const int FirstSweepDelaySeconds = 120;

    // List every column with a default: a raw INSERT must not skip one.
    public const string EnqueueSql = """
        INSERT INTO "CloudinaryDeletions" ("Path", "DeliveryType", "Account", "Attempts", "NextAttemptAt", "CreatedAt")
        SELECT p, @type, @account, 0, now() + (@delay * interval '1 second'), now() FROM unnest(@paths) AS p
        RETURNING "Id", "Path"
        """;

    public const string EnqueueUserAssetsSql = $"""
        INSERT INTO "CloudinaryDeletions" ("Path", "DeliveryType", "Account", "Attempts", "NextAttemptAt", "CreatedAt")
        SELECT DISTINCT a.p, '{CloudinaryDeliveryTypes.Upload}', '{CloudinaryAccounts.Main}', 0, now() + (@delay * interval '1 second'), now() FROM (
            SELECT "FilePath" AS p FROM "UserPhotos" WHERE "UserId" = @user
            UNION ALL
            SELECT "ProfilePhotoPath" FROM "Users" WHERE "Id" = @user AND "ProfilePhotoPath" IS NOT NULL) a
        RETURNING "Id", "Path"
        """;

    public static async Task<IReadOnlyList<DeletionRow>> EnqueueUserAssetsAsync(ApplicationDbContext db, Guid userId, CancellationToken ct = default)
        => await db.Database.SqlQueryRaw<DeletionRow>(EnqueueUserAssetsSql,
                new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = userId },
                new NpgsqlParameter("delay", NpgsqlDbType.Integer) { Value = FirstSweepDelaySeconds })
            .ToListAsync(ct);

    public const string MarkDoneSql = """
        UPDATE "CloudinaryDeletions" SET "DoneAt" = now(), "LastError" = NULL WHERE "Id" = ANY(@ids) AND "DoneAt" IS NULL
        """;

    public async Task<IReadOnlyList<DeletionRow>> EnqueueAsync(
        IReadOnlyCollection<string> paths, string account = CloudinaryAccounts.Main, string deliveryType = CloudinaryDeliveryTypes.Upload,
        CancellationToken ct = default)
    {
        if (paths.Count == 0) return [];
        // RunNowAsync and the main sweeper delete with the main client only; a face-account row queued here would be marked done while the asset lives (use FaceDeletionQueue).
        if (account != CloudinaryAccounts.Main || deliveryType != CloudinaryDeliveryTypes.Upload)
            throw new ArgumentException("This queue deletes main-account public photos only.", nameof(account));
        return await db.Database.SqlQueryRaw<DeletionRow>(EnqueueSql,
                new NpgsqlParameter("type", NpgsqlDbType.Varchar) { Value = deliveryType },
                new NpgsqlParameter("account", NpgsqlDbType.Varchar) { Value = account },
                new NpgsqlParameter("delay", NpgsqlDbType.Integer) { Value = FirstSweepDelaySeconds },
                new NpgsqlParameter("paths", NpgsqlDbType.Array | NpgsqlDbType.Varchar) { Value = paths.ToArray() })
            .ToListAsync(ct);
    }

    public async Task RunNowAsync(IReadOnlyList<DeletionRow> rows, CancellationToken ct = default)
    {
        if (rows.Count == 0) return;
        var done = new List<long>(rows.Count);
        foreach (var row in rows)
        {
            try
            {
                await photos.DeletePhotoAsync(row.Path);
                done.Add(row.Id);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, PhotoCleanupLog.OrphanLog, row.Path);
            }
        }
        if (done.Count == 0) return;
        try
        {
            await db.Database.ExecuteSqlRawAsync(MarkDoneSql, [new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = done.ToArray() }], ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "photo.deletion.mark {Count}", done.Count);
        }
    }

    public async Task DiscardAsync(IReadOnlyCollection<string> paths)
    {
        if (paths.Count == 0) return;
        try
        {
            await RunNowAsync(await EnqueueAsync(paths));
        }
        catch (Exception ex)
        {
            foreach (var path in paths) logger.LogWarning(ex, PhotoCleanupLog.OrphanLog, path);
        }
    }
}

internal static class PhotoCleanupLog
{
    public const string OrphanLog = "photo.orphan {Path}";
}
