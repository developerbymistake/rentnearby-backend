using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.FaceApi;

public sealed class FaceCheckStore(ApplicationDbContext db) : IFaceCheckStore
{
    public async Task<FaceUserFacts?> GetFactsAsync(Guid userId)
    {
        var row = await db.Database.SqlQueryRaw<FactsRow>(FaceApiSql.FactsSql, Uuid("user", userId)).AsNoTracking().FirstOrDefaultAsync();
        return row is null ? null : new FaceUserFacts(row.FaceStatus, row.FaceVerifiedAt, row.PhotoCount);
    }

    public async Task<IReadOnlyList<DateTime>> TryTimesAsync(Guid userId)
        => await db.Database.SqlQueryRaw<DateTime>(FaceApiSql.TryTimesSql, Uuid("user", userId)).ToListAsync();

    public async Task<FaceCheckRow?> FindByKeyAsync(Guid userId, string key)
        => await First(FaceApiSql.FindByKeySql, Uuid("user", userId), new NpgsqlParameter("key", NpgsqlDbType.Varchar) { Value = key });

    public async Task<FaceCheckRow?> GetAsync(Guid userId, Guid checkId)
        => await First(FaceApiSql.GetSql, Uuid("id", checkId), Uuid("user", userId));

    public async Task<FaceCheckRow?> LastAsync(Guid userId) => await First(FaceApiSql.LastSql, Uuid("user", userId));

    public async Task<bool> InsertQueuedAsync(FaceQueuedInsert i)
    {
        var rows = await db.Database.SqlQueryRaw<Guid>(FaceApiSql.InsertQueuedSql,
            Uuid("id", i.Id), Uuid("user", i.UserId),
            new NpgsqlParameter("key", NpgsqlDbType.Varchar) { Value = i.Key },
            new NpgsqlParameter("challenge", NpgsqlDbType.Varchar) { Value = i.Challenge },
            new NpgsqlParameter("model", NpgsqlDbType.Varchar) { Value = i.ModelVersion },
            new NpgsqlParameter("photos", NpgsqlDbType.Smallint) { Value = (short)i.PhotoCount },
            new NpgsqlParameter("frames", NpgsqlDbType.Smallint) { Value = (short)i.FrameCount },
            new NpgsqlParameter("device", NpgsqlDbType.Varchar) { Value = (object?)i.DeviceHash ?? DBNull.Value },
            new NpgsqlParameter("lat", NpgsqlDbType.Real) { Value = i.Latitude },
            new NpgsqlParameter("lon", NpgsqlDbType.Real) { Value = i.Longitude },
            new NpgsqlParameter("accuracy", NpgsqlDbType.Smallint) { Value = i.AccuracyM },
            new NpgsqlParameter("mock", NpgsqlDbType.Boolean) { Value = i.Mock },
            new NpgsqlParameter("paths", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = i.FramePaths },
            new NpgsqlParameter("expires", NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(i.FramesExpireAt, DateTimeKind.Utc) }).ToListAsync();
        return rows.Count == 1;
    }

    public async Task<int> QueuedCountAsync(int cap)
        => (await db.Database.SqlQueryRaw<int>(FaceApiSql.QueuedCountSql, new NpgsqlParameter("cap", NpgsqlDbType.Integer) { Value = cap }).ToListAsync()).FirstOrDefault();

    private async Task<FaceCheckRow?> First(string sql, params NpgsqlParameter[] args)
    {
        var row = await db.Database.SqlQueryRaw<CheckRow>(sql, args).AsNoTracking().FirstOrDefaultAsync();
        return row is null ? null : new FaceCheckRow(row.Id, row.State, DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc), row.Reason);
    }

    private static NpgsqlParameter Uuid(string name, Guid value) => new(name, NpgsqlDbType.Uuid) { Value = value };

    private sealed class FactsRow
    {
        public string FaceStatus { get; set; } = string.Empty;
        public DateTime? FaceVerifiedAt { get; set; }
        public int PhotoCount { get; set; }
    }

    private sealed class CheckRow
    {
        public Guid Id { get; set; }
        public string State { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public string? Reason { get; set; }
    }
}
