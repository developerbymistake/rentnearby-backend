using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.FaceStages;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Infrastructure.Services.FaceAdmin;

public sealed class FaceRecheckCandidate
{
    public Guid UserId { get; set; }
    public Guid CheckId { get; set; }
    public byte[] Embedding { get; set; } = [];
}

// A verified user's new photos are compared with the verified face after the upload. No match (or no face) takes the tick away.
// Anything that gives no answer (models not ready, a failed fetch, an older embedding) leaves the photo marked and the tick in place.
public sealed class FacePhotoRecheckService(
    IServiceScopeFactory scopes, IOptions<FaceOptions> face, IFaceFlags flags, IFaceReadiness readiness, IFaceModelSet models,
    IFaceImageDecoder decoder, IFaceProfilePhotos photos, FaceStageOptions stage, ILogger<FacePhotoRecheckService> logger) : BackgroundService
{
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(10);
    public const int Batch = 10;

    // Walks the marked users by id and starts again at the end, so one that cannot be checked never holds back the rest.
    private Guid _after = Guid.Empty;

    public const string CandidatesSql = $"""
        SELECT v."UserId", v."CheckId", v."Embedding"
        FROM (SELECT DISTINCT "UserId" FROM "UserPhotos" WHERE "FaceRecheckDue" AND "UserId" > @after) d
        JOIN "Users" u ON u."Id" = d."UserId" AND u."FaceStatus" = '{FaceStatuses.Verified}'
        JOIN "FaceVerifications" v ON v."UserId" = d."UserId" AND v."EmbeddingModel" = @model
        ORDER BY v."UserId" LIMIT @batch
        """;

    public const string DueSql = """
        SELECT "Id" AS "Value" FROM "UserPhotos" WHERE "UserId" = @user AND "FaceRecheckDue"
        """;

    public const string StillVerifiedSql = $"""
        SELECT u."Id" AS "Value" FROM "Users" u JOIN "FaceVerifications" v ON v."UserId" = u."Id"
        WHERE u."Id" = @user AND u."FaceStatus" = '{FaceStatuses.Verified}' AND v."CheckId" = @check
        """;

    public const string ClearDueSql = """
        UPDATE "UserPhotos" SET "FaceRecheckDue" = FALSE WHERE "UserId" = @user AND "Id" = ANY(@ids)
        """;

    public const string ClearAllDueSql = """
        UPDATE "UserPhotos" SET "FaceRecheckDue" = FALSE WHERE "UserId" = @user
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!face.Value.Enabled) return;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("face.recheck.failed {Error}", ex.GetType().Name);
                }
                await Task.Delay(Poll, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        if (readiness.Missing() is not null || !await flags.VerifyEnabledAsync()) return;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await db.Database.SqlQueryRaw<FaceRecheckCandidate>(CandidatesSql,
            Uuid("after", _after),
            new NpgsqlParameter("model", NpgsqlDbType.Varchar) { Value = models.EmbeddingModel },
            new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = Batch }).ToListAsync(ct);
        _after = rows.Count < Batch ? Guid.Empty : rows[^1].UserId;
        foreach (var row in rows)
        {
            try
            {
                await CheckAsync(db, row, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("face.recheck.user_failed {Error}", ex.GetType().Name);
            }
        }
    }

    // Which of the marked photos show the verified person. A photo with no face does not.
    public (List<Guid> Shown, List<Guid> NotShown) Compare(float[] person, IReadOnlyList<FaceProfilePhoto> marked)
    {
        var shown = new List<Guid>();
        var notShown = new List<Guid>();
        foreach (var photo in marked)
            (FacePhotoMatch.Shows(person, FacePhotoMatch.Vectors(models, decoder, photo.Bytes, stage), models.MatchThreshold) ? shown : notShown).Add(photo.Id);
        return (shown, notShown);
    }

    private async Task CheckAsync(ApplicationDbContext db, FaceRecheckCandidate row, CancellationToken ct)
    {
        if (FaceEmbeddings.FromBytes(row.Embedding, models.Embedder.Dimensions) is not { } person) return;
        var due = await db.Database.SqlQueryRaw<Guid>(DueSql, Uuid("user", row.UserId)).ToListAsync(ct);
        if (due.Count == 0) return;
        var loaded = await photos.LoadAsync(row.UserId, stage.ProfilePhotosMax, ct);
        var (shown, notShown) = Compare(person, loaded.Where(p => due.Contains(p.Id)).ToList());

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // The lock every photo change takes: what is decided here is about the photos the user has now.
        await db.Database.SqlQueryRaw<Guid>(FaceAdminSql.LockUserSql, Uuid("user", row.UserId)).ToListAsync(ct);
        var verified = await db.Database.SqlQueryRaw<Guid>(StillVerifiedSql, Uuid("user", row.UserId), Uuid("check", row.CheckId)).ToListAsync(ct);
        if (verified.Count == 0) return;
        var present = await db.Database.SqlQueryRaw<Guid>(DueSql, Uuid("user", row.UserId)).ToListAsync(ct);
        var bad = notShown.Where(present.Contains).ToList();
        if (bad.Count > 0)
        {
            await db.Database.ExecuteSqlRawAsync(UserPhotosService.ResetStatusSql, [Uuid("user", row.UserId)], ct);
            await db.Database.ExecuteSqlRawAsync(ClearAllDueSql, [Uuid("user", row.UserId)], ct);
            await InboxPush.WriteOnceAsync(db, [FaceNoticeCopy.Retake(row.UserId, bad[0])], ct);
            logger.LogInformation("face.recheck.removed {UserId}", row.UserId);
        }
        else
        {
            await db.Database.ExecuteSqlRawAsync(ClearDueSql,
                [Uuid("user", row.UserId), new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = shown.ToArray() }], ct);
        }
        await tx.CommitAsync(ct);
    }

    private static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };
}
