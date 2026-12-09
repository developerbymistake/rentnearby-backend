using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Infrastructure.Services.FaceAdmin;

public sealed class ReembedCandidate
{
    public Guid UserId { get; set; }
    public string SelfiePath { get; set; } = string.Empty;
    public string EmbeddingModel { get; set; } = string.Empty;
}

public sealed class FaceReembedService(
    IServiceScopeFactory scopes, IOptions<FaceAdminOptions> admin, IOptions<FaceOptions> face, ILogger<FaceReembedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (!face.Value.Enabled || !admin.Value.ReembedEnabled) return;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var (done, skipped) = await RunPassAsync(stoppingToken);
                    if (done + skipped > 0) logger.LogInformation("face.reembed.pass {Done} {Skipped}", done, skipped);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("face.reembed.failed {Error}", ex.GetType().Name);
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, admin.Value.ReembedIdleSeconds)), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task<(int Done, int Skipped)> RunPassAsync(CancellationToken ct)
    {
        var o = admin.Value;
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var models = sp.GetRequiredService<IFaceModelSet>();
        var store = sp.GetRequiredService<IFacePhotoStore>();
        var decoder = sp.GetRequiredService<IFaceImageDecoder>();
        var stage = sp.GetRequiredService<FaceStageOptions>();

        int done = 0, skipped = 0;
        var after = Guid.Empty;
        while (!ct.IsCancellationRequested)
        {
            var rows = await db.Database.SqlQueryRaw<ReembedCandidate>(FaceAdminSql.ReembedCandidatesSql,
                new NpgsqlParameter("current", NpgsqlDbType.Varchar) { Value = models.EmbeddingModel },
                new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = after },
                new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = Math.Max(1, o.ReembedBatch) }).ToListAsync(ct);
            if (rows.Count == 0) break;
            foreach (var row in rows)
            {
                after = row.UserId;
                if (await ReembedOneAsync(db, models, store, decoder, stage, row, ct)) done++;
                else skipped++;
                if (o.ReembedPauseMilliseconds > 0) await Task.Delay(o.ReembedPauseMilliseconds, ct);
            }
        }
        return (done, skipped);
    }

    private async Task<bool> ReembedOneAsync(
        ApplicationDbContext db, IFaceModelSet models, IFacePhotoStore store, IFaceImageDecoder decoder, FaceStageOptions stage, ReembedCandidate row, CancellationToken ct)
    {
        try
        {
            var bytes = await store.ReadAsync(row.UserId, row.SelfiePath, ct);
            if (bytes is null) return false;
            var image = decoder.Decode(bytes, stage.DecodeMaxEdgePx);
            var face = models.Detector.Detect(image).Where(f => f.Score >= stage.MinFaceScore).OrderByDescending(f => f.Width * f.Height).FirstOrDefault();
            if (face is null) return false;
            var vector = FaceEmbeddings.ToBytes(models.Embedder.Embed(image, face));
            var changed = await db.Database.ExecuteSqlRawAsync(FaceAdminSql.ReembedUpdateSql,
            [
                new NpgsqlParameter("embedding", NpgsqlDbType.Bytea) { Value = vector },
                new NpgsqlParameter("current", NpgsqlDbType.Varchar) { Value = models.EmbeddingModel },
                new NpgsqlParameter("version", NpgsqlDbType.Varchar) { Value = models.ModelVersion },
                new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = row.UserId },
                new NpgsqlParameter("old", NpgsqlDbType.Varchar) { Value = row.EmbeddingModel },
            ], ct);
            return changed == 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("face.reembed.row_failed {Error}", ex.GetType().Name);
            return false;
        }
    }
}
