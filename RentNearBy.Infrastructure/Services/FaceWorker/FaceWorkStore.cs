using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

public sealed record FaceRowRef(Guid CheckId, Guid UserId, string IdempotencyKey, int Attempt = 0);

public sealed record FaceQueueStats(int Queued, int Running, int OldestQueuedSeconds);

// Table access of the worker. Each call opens its own scope, so no connection or transaction is held while a model runs.
public interface IFaceWorkStore
{
    Task<FaceWorkItem?> ClaimAsync(CancellationToken ct);

    Task<bool> CompletePassAsync(Guid checkId, int attempt, FacePassData pass, int reviewSeconds, CancellationToken ct);

    Task<bool> FinishRejectedAsync(Guid checkId, int attempt, Guid userId, string state, string reasonCode, string? modelVersion, CancellationToken ct);

    Task<bool> RequeueAsync(Guid checkId, int attempt, int maxAttempts, bool refund, int retryDelaySeconds, CancellationToken ct);

    Task<IReadOnlyList<FaceRowRef>> ExpireQueuedAsync(TimeSpan maxAge, int batch, CancellationToken ct);

    Task<IReadOnlyList<Guid>> RequeueStaleAsync(TimeSpan timeout, int maxAttempts, int batch, CancellationToken ct);

    Task<IReadOnlyList<FaceRowRef>> StaleDeadAsync(TimeSpan timeout, int maxAttempts, int batch, CancellationToken ct);

    Task<FaceQueueStats> StatsAsync(int cap, CancellationToken ct);
}

public sealed class FaceWorkStore(IServiceScopeFactory scopes) : IFaceWorkStore
{
    public async Task<FaceWorkItem?> ClaimAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = (await db.Database.SqlQueryRaw<ClaimRow>(FaceWorkerSql.ClaimSql).ToListAsync(ct)).FirstOrDefault();
        return row is null ? null : new FaceWorkItem(row.Id, row.UserId, row.IdempotencyKey, row.Challenge, row.PhotoCount, row.FrameCount, row.FramePaths ?? [],
            row.DeviceHash, row.Latitude, row.Longitude, row.AccuracyM, row.MockLocation, row.Attempt, DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc));
    }

    public async Task<bool> CompletePassAsync(Guid checkId, int attempt, FacePassData pass, int reviewSeconds, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var moved = await db.Database.SqlQueryRaw<int>(FaceWorkerSql.PassSql,
                Uuid("id", checkId), Attempt(attempt),
                new NpgsqlParameter("model", NpgsqlDbType.Varchar) { Value = pass.ModelVersion },
                new NpgsqlParameter("match", NpgsqlDbType.Real) { Value = pass.MatchScore },
                new NpgsqlParameter("spoof", NpgsqlDbType.Real) { Value = pass.SpoofScore },
                new NpgsqlParameter("challenge", NpgsqlDbType.Boolean) { Value = pass.ChallengePassed },
                new NpgsqlParameter("integrity", NpgsqlDbType.Varchar) { Value = pass.IntegritySummary },
                new NpgsqlParameter("duplicate", NpgsqlDbType.Boolean) { Value = pass.DuplicateFlag },
                new NpgsqlParameter("duplicateOf", NpgsqlDbType.Uuid) { Value = (object?)pass.DuplicateOfUserId ?? DBNull.Value },
                new NpgsqlParameter("embedding", NpgsqlDbType.Bytea) { Value = pass.Embedding },
                new NpgsqlParameter("keep", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = pass.KeepFramePaths.ToArray() },
                new NpgsqlParameter("reviewSeconds", NpgsqlDbType.Integer) { Value = reviewSeconds },
                Ids("photoIds", pass.PhotoIds), Ids("noFace", pass.NoFacePhotoIds), Ids("noMatch", pass.NoMatchPhotoIds),
                new NpgsqlParameter("protrusion", NpgsqlDbType.Real) { Value = (object?)pass.Protrusion ?? DBNull.Value },
                new NpgsqlParameter("mismatch", NpgsqlDbType.Boolean) { Value = pass.LandmarkMismatch })
            .ToListAsync(ct);
        return moved.FirstOrDefault() == 1;
    }

    public async Task<bool> FinishRejectedAsync(Guid checkId, int attempt, Guid userId, string state, string reasonCode, string? modelVersion, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!string.IsNullOrWhiteSpace(modelVersion))
            await db.Database.ExecuteSqlRawAsync(FaceWorkerSql.SetModelVersionSql,
                [new NpgsqlParameter("model", NpgsqlDbType.Varchar) { Value = modelVersion }, Uuid("id", checkId), Attempt(attempt)], ct);
        var moved = await FaceCheckFinish.RejectAsync(db, checkId, state, reasonCode, attempt, ct);
        if (moved)
            await db.Database.ExecuteSqlRawAsync(FaceWorkerSql.ResetUserSql,
                [new NpgsqlParameter("status", NpgsqlDbType.Varchar) { Value = UserStatusAfter(state) }, Uuid("user", userId)], ct);
        await tx.CommitAsync(ct);
        return moved;
    }

    public static string UserStatusAfter(string state) => state == FaceCheckStates.AutoRejected ? FaceStatuses.Rejected : FaceStatuses.None;

    public async Task<bool> RequeueAsync(Guid checkId, int attempt, int maxAttempts, bool refund, int retryDelaySeconds, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await db.Database.SqlQueryRaw<Guid>(FaceWorkerSql.RequeueSql, Uuid("id", checkId), Attempt(attempt),
            new NpgsqlParameter("refund", NpgsqlDbType.Integer) { Value = refund ? 1 : 0 },
            new NpgsqlParameter("delaySeconds", NpgsqlDbType.Integer) { Value = retryDelaySeconds },
            new NpgsqlParameter("maxAttempts", NpgsqlDbType.Integer) { Value = maxAttempts }).ToListAsync(ct);
        return rows.Count == 1;
    }

    public async Task<IReadOnlyList<FaceRowRef>> ExpireQueuedAsync(TimeSpan maxAge, int batch, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await db.Database.SqlQueryRaw<RefRow>(FaceWorkerSql.ExpireQueuedSql,
            new NpgsqlParameter("maxAge", NpgsqlDbType.Integer) { Value = (int)maxAge.TotalSeconds },
            new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = batch }).ToListAsync(ct);
        return rows.Select(r => new FaceRowRef(r.Id, r.UserId, r.IdempotencyKey, r.Attempt)).ToList();
    }

    public async Task<IReadOnlyList<Guid>> RequeueStaleAsync(TimeSpan timeout, int maxAttempts, int batch, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.Database.SqlQueryRaw<Guid>(FaceWorkerSql.RequeueStaleSql, StaleArgs(timeout, maxAttempts, batch)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<FaceRowRef>> StaleDeadAsync(TimeSpan timeout, int maxAttempts, int batch, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await db.Database.SqlQueryRaw<RefRow>(FaceWorkerSql.StaleDeadSql, StaleArgs(timeout, maxAttempts, batch)).ToListAsync(ct);
        return rows.Select(r => new FaceRowRef(r.Id, r.UserId, r.IdempotencyKey, r.Attempt)).ToList();
    }

    public async Task<FaceQueueStats> StatsAsync(int cap, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = (await db.Database.SqlQueryRaw<StatsRow>(FaceWorkerSql.StatsSql, new NpgsqlParameter("cap", NpgsqlDbType.Integer) { Value = cap }).ToListAsync(ct)).First();
        return new FaceQueueStats(row.Queued, row.Running, row.OldestQueuedSeconds);
    }

    private static NpgsqlParameter[] StaleArgs(TimeSpan timeout, int maxAttempts, int batch) =>
    [
        new("timeout", NpgsqlDbType.Integer) { Value = (int)timeout.TotalSeconds },
        new("maxAttempts", NpgsqlDbType.Integer) { Value = maxAttempts },
        new("batch", NpgsqlDbType.Integer) { Value = batch },
    ];

    private static NpgsqlParameter Ids(string name, IReadOnlyList<Guid>? ids)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids?.ToArray() ?? [] };

    private static NpgsqlParameter Attempt(int attempt) => new("attempt", NpgsqlDbType.Smallint) { Value = (short)attempt };

    private static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };

    private sealed class ClaimRow
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string IdempotencyKey { get; set; } = string.Empty;
        public string Challenge { get; set; } = string.Empty;
        public short PhotoCount { get; set; }
        public short FrameCount { get; set; }
        public string[]? FramePaths { get; set; }
        public string? DeviceHash { get; set; }
        public float? Latitude { get; set; }
        public float? Longitude { get; set; }
        public short? AccuracyM { get; set; }
        public bool? MockLocation { get; set; }
        public short Attempt { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    private sealed class RefRow
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string IdempotencyKey { get; set; } = string.Empty;
        public short Attempt { get; set; }
    }

    private sealed class StatsRow
    {
        public int Queued { get; set; }
        public int Running { get; set; }
        public int OldestQueuedSeconds { get; set; }
    }
}
