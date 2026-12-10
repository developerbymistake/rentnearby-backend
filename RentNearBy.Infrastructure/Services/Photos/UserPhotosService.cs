using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.TaxiRequests;

namespace RentNearBy.Infrastructure.Services.Photos;

public sealed class UserPhotoRow
{
    public Guid Id { get; set; }
    public short Position { get; set; }
    public string PhotoUrl { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public bool FaceRecheckDue { get; set; }
}

public sealed record UserPhotoState(string? MirrorPath, IReadOnlyList<UserPhotoRow> Rows, string FaceStatus = FaceStatuses.None);

public sealed record UserPhotosApply(string? ErrorType, IReadOnlyList<DeletionRow> Deletions)
{
    public static UserPhotosApply Fail(string type) => new(type, []);
}

public sealed class UserPhotosService(ApplicationDbContext db, CloudinaryDeletionQueue deletions, ILogger<UserPhotosService> logger)
{
    public const string ListSql = """
        SELECT "Id", "Position", "PhotoUrl" AS "Url" FROM "UserPhotos" WHERE "UserId" = @user ORDER BY "Position"
        """;

    public const string CountSql = """
        SELECT count(*)::int AS "Value" FROM "UserPhotos" WHERE "UserId" = @user
        """;

    public const string ProfileExistsSql = """
        SELECT EXISTS (SELECT 1 FROM "UserProfiles" WHERE "UserId" = @user) AS "Value"
        """;

    public const string OwnedCountSql = """
        SELECT count(*)::int AS "Value" FROM "UserPhotos" WHERE "UserId" = @user AND "Id" = ANY(@ids)
        """;

    public const string LockUserSql = """
        SELECT "ProfilePhotoPath" AS "Value" FROM "Users" WHERE "Id" = @user FOR UPDATE
        """;

    public const string FaceStatusSql = """
        SELECT "FaceStatus" AS "Value" FROM "Users" WHERE "Id" = @user
        """;

    public const string ReadRowsSql = """
        SELECT "Id", "Position", "PhotoUrl", "FilePath", "CreatedAt", "FaceRecheckDue" FROM "UserPhotos" WHERE "UserId" = @user ORDER BY "Position"
        """;

    // A reorder is two statements: the unique index on UserId + Position is not deferrable.
    public const string DeleteRowsSql = """
        DELETE FROM "UserPhotos" WHERE "UserId" = @user
        """;

    public const string InsertRowsSql = """
        INSERT INTO "UserPhotos" ("Id", "UserId", "Position", "PhotoUrl", "FilePath", "CreatedAt", "FaceRecheckDue")
        SELECT t.i, @user, t.p, t.u, t.f, t.c, t.d FROM unnest(@ids, @positions, @urls, @paths, @created, @due) AS t(i, p, u, f, c, d)
        """;

    public const string MirrorSql = """
        UPDATE "Users" SET "ProfilePhotoUrl" = @url, "ProfilePhotoPath" = @path,
            "ProfilePhotoUpdatedAt" = CASE WHEN "ProfilePhotoPath" IS DISTINCT FROM @path THEN now() ELSE "ProfilePhotoUpdatedAt" END,
            "UpdatedAt" = now()
        WHERE "Id" = @user
        """;

    public static readonly string ResetStatusSql = $$"""
        UPDATE "Users" SET "FaceStatus" = '{{FaceStatuses.None}}', "FaceVerifiedAt" = NULL WHERE "Id" = @user AND ("FaceStatus" <> '{{FaceStatuses.None}}' OR "FaceVerifiedAt" IS NOT NULL)
        """;

    public static readonly string PendingFramesSql = $$"""
        SELECT p AS "Value" FROM (SELECT "FramePaths" FROM "FaceChecks" WHERE "UserId" = @user AND "State" IN ('{{FaceCheckStates.Queued}}', '{{FaceCheckStates.Running}}', '{{FaceCheckStates.AwaitingAdmin}}') FOR UPDATE) f,
            unnest(f."FramePaths") AS p
        """;

    public static readonly string RetakeSql = $$"""
        UPDATE "FaceChecks" SET "State" = '{{FaceCheckStates.Retake}}', "Decision" = '{{FaceCheckStates.Retake}}', "DecidedAt" = now(), "FinishedAt" = COALESCE("FinishedAt", now()),
            "FramePaths" = ARRAY[]::text[], "FramesExpireAt" = NULL, "MatchScore" = NULL, "SpoofScore" = NULL, "ChallengePassed" = NULL,
            "DuplicateFlag" = FALSE, "DuplicateOfUserId" = NULL, "Latitude" = NULL, "Longitude" = NULL, "AccuracyM" = NULL,
            "MockLocation" = NULL, "IpCity" = NULL, "Embedding" = NULL, "DecisionReason" = NULL,
            "PhotoIds" = ARRAY[]::uuid[], "NoFacePhotoIds" = ARRAY[]::uuid[], "NoMatchPhotoIds" = ARRAY[]::uuid[], "Protrusion" = NULL, "LandmarkMismatch" = false
        WHERE "UserId" = @user AND "State" IN ('{{FaceCheckStates.Queued}}', '{{FaceCheckStates.Running}}', '{{FaceCheckStates.AwaitingAdmin}}')
        """;

    public async Task<List<UserPhotoItem>> ListAsync(Guid userId, CancellationToken ct = default)
        => await db.Database.SqlQueryRaw<UserPhotoItem>(ListSql, User(userId)).ToListAsync(ct);

    public async Task<int> CountAsync(Guid userId, CancellationToken ct = default)
        => (await db.Database.SqlQueryRaw<int>(CountSql, User(userId)).ToListAsync(ct)).FirstOrDefault();

    public async Task<bool> OwnsListAsync(Guid userId, CancellationToken ct = default)
        => await CountAsync(userId, ct) > 0
           || (await db.Database.SqlQueryRaw<bool>(ProfileExistsSql, User(userId)).ToListAsync(ct)).FirstOrDefault();

    public async Task<bool> OwnsAllAsync(Guid userId, IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return true;
        var owned = (await db.Database.SqlQueryRaw<int>(OwnedCountSql, User(userId),
            new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids.ToArray() }).ToListAsync(ct)).FirstOrDefault();
        return owned == ids.Count;
    }

    public async Task<UserPhotoState?> LockAsync(Guid userId, CancellationToken ct = default)
    {
        var mirror = await db.Database.SqlQueryRaw<string>(LockUserSql, User(userId)).ToListAsync(ct);
        if (mirror.Count == 0) return null;
        var rows = await db.Database.SqlQueryRaw<UserPhotoRow>(ReadRowsSql, User(userId)).ToListAsync(ct);
        var status = (await db.Database.SqlQueryRaw<string>(FaceStatusSql, User(userId)).ToListAsync(ct)).FirstOrDefault();
        return new UserPhotoState(mirror[0], rows, status ?? FaceStatuses.None);
    }

    public async Task<UserPhotosApply> ApplyBatchAsync(
        Guid userId, IReadOnlyList<PhotoPlanItem> items, IReadOnlyDictionary<string, NewPhoto> uploaded, CancellationToken ct = default)
        => await LockTimeout.RunAsync(() => PgRetry.OnceAsync(db, async c =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await LockTimeout.SetAsync(db, c);
            var state = await LockAsync(userId, c);
            if (state is null) return UserPhotosApply.Fail(SocialErrorTypes.ProfileRequired);
            var final = UserPhotoPlan.Resolve(state.Rows, items, uploaded);
            if (final is null) return UserPhotosApply.Fail(SocialErrorTypes.PhotoPlanInvalid);
            var applied = await ApplyAsync(userId, state, final, c);
            await tx.CommitAsync(c);
            return applied;
        }, ct, logger), UserPhotosApply.Fail(SocialErrorTypes.TooManyRequests));

    public async Task<UserPhotosApply> ApplyAsync(Guid userId, UserPhotoState state, IReadOnlyList<FinalPhoto> final, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync(DeleteRowsSql, [User(userId)], ct);
        if (final.Count > 0)
        {
            await db.Database.ExecuteSqlRawAsync(InsertRowsSql,
            [
                User(userId),
                new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = final.Select(f => f.Id).ToArray() },
                new NpgsqlParameter("positions", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = final.Select((_, i) => (short)(i + 1)).ToArray() },
                new NpgsqlParameter("urls", NpgsqlDbType.Array | NpgsqlDbType.Varchar) { Value = final.Select(f => f.Url).ToArray() },
                new NpgsqlParameter("paths", NpgsqlDbType.Array | NpgsqlDbType.Varchar) { Value = final.Select(f => f.Path).ToArray() },
                new NpgsqlParameter("created", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = final.Select(f => DateTime.SpecifyKind(f.CreatedAt, DateTimeKind.Utc)).ToArray() },
                new NpgsqlParameter("due", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = final.Select(f => UserPhotoPlan.RecheckDue(f, state.FaceStatus)).ToArray() },
            ], ct);
        }
        var main = final.Count > 0 ? final[0] : null;
        await db.Database.ExecuteSqlRawAsync(MirrorSql,
        [
            User(userId),
            new NpgsqlParameter("url", NpgsqlDbType.Varchar) { Value = (object?)main?.Url ?? DBNull.Value },
            new NpgsqlParameter("path", NpgsqlDbType.Varchar) { Value = (object?)main?.Path ?? DBNull.Value },
        ], ct);

        var queued = new List<DeletionRow>();
        queued.AddRange(await deletions.EnqueueAsync(UserPhotoPlan.RemovedPaths(state.Rows, state.MirrorPath, final), ct: ct));
        if (UserPhotoPlan.ResetNeeded(state.Rows, final, state.FaceStatus)) await ResetFaceAsync(userId, ct);
        return new UserPhotosApply(null, queued);
    }

    private async Task ResetFaceAsync(Guid userId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync(ResetStatusSql, [User(userId)], ct);
        var frames = await db.Database.SqlQueryRaw<string>(PendingFramesSql, User(userId)).ToListAsync(ct);
        await db.Database.ExecuteSqlRawAsync(RetakeSql, [User(userId)], ct);
        // Face-account rows wait for the face lane's sweeper (ClaimSql only claims main/upload); the paths are kept here, never dropped.
        await deletions.EnqueueAsync(frames, CloudinaryAccounts.Face, CloudinaryDeliveryTypes.Authenticated, ct);
    }

    public async Task<IReadOnlyList<DeletionRow>> ClearRowsAsync(Guid userId, string? keepPath, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<UserPhotoRow>(ReadRowsSql, User(userId)).ToListAsync(ct);
        if (rows.Count == 0) return [];
        await db.Database.ExecuteSqlRawAsync(DeleteRowsSql, [User(userId)], ct);
        var queued = await deletions.EnqueueAsync(rows.Select(r => r.FilePath).Where(f => f != keepPath).Distinct().ToList(), ct: ct);
        await ResetFaceAsync(userId, ct);
        return queued;
    }

    private static NpgsqlParameter User(Guid id) => new("user", NpgsqlDbType.Uuid) { Value = id };
}
