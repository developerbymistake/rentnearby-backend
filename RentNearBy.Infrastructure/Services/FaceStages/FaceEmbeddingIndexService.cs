using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.FaceStages;

public sealed class FaceEmbeddingIndexService(IServiceScopeFactory scopes, FaceStageOptions options, ILogger<FaceEmbeddingIndexService> logger) : IFaceEmbeddingIndex
{
    private readonly FaceDuplicateIndex _index = new();
    private readonly SemaphoreSlim _reload = new(1, 1);
    private long _loadedAtTicks;
    private volatile bool _everLoaded;
    private volatile bool _truncated;

    public async Task<DuplicateScan> FindAsync(float[] query, IReadOnlyList<string> modelKeys, Guid exceptUser, float threshold, CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct);
        var (user, complete) = _index.Find(query, modelKeys, exceptUser, threshold, TimeSpan.FromMilliseconds(options.DuplicateScanBudgetMs));
        // A table over the cap leaves vectors out of the index: the answer is then never "checked everyone".
        return new DuplicateScan(user, complete && !_truncated);
    }

    public void Add(Guid userId, string modelKey, float[] vector) => _index.Add(userId, modelKey, vector);

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (Fresh()) return;
        await _reload.WaitAsync(ct);
        try
        {
            if (Fresh()) return;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var rows = await db.Database.SqlQueryRaw<VectorRow>(FaceStageSql.EmbeddingsSql, new NpgsqlParameter("max", NpgsqlDbType.Integer) { Value = options.DuplicateMaxVectors + 1 }).ToListAsync(ct);
            var vectors = rows.Select(r => (r.UserId, r.Model, Vector: FaceEmbeddings.FromBytes(r.Embedding))).Where(r => r.Vector is not null).Select(r => (r.UserId, r.Model, r.Vector!));
            var skipped = _index.Load(vectors, options.DuplicateMaxVectors);
            _truncated = skipped > 0;
            if (skipped > 0) logger.LogWarning("face.duplicate.vectors.skipped {Count}", skipped);
            _everLoaded = true;
            Interlocked.Exchange(ref _loadedAtTicks, DateTime.UtcNow.Ticks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("face.duplicate.reload.failed {Kind}", ex.GetType().Name);
            if (!_everLoaded) throw new FaceStageUnavailableException("duplicate");
            // Keep serving the old set; the next call retries after the interval.
            Interlocked.Exchange(ref _loadedAtTicks, DateTime.UtcNow.Ticks);
        }
        finally
        {
            _reload.Release();
        }
    }

    private bool Fresh() => _loadedAtTicks != 0 && DateTime.UtcNow.Ticks - Interlocked.Read(ref _loadedAtTicks) < TimeSpan.FromSeconds(options.DuplicateReloadSeconds).Ticks;

    public sealed class VectorRow
    {
        public Guid UserId { get; set; }
        public byte[]? Embedding { get; set; }
        public string Model { get; set; } = string.Empty;
    }
}
