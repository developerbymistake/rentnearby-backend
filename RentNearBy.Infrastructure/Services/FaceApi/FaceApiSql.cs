using RentNearBy.Core.Models;

namespace RentNearBy.Infrastructure.Services.FaceApi;

public static class FaceApiSql
{
    public const string FactsSql = """
        SELECT u."FaceStatus", u."FaceVerifiedAt",
               (SELECT count(*)::int FROM "UserPhotos" p WHERE p."UserId" = u."Id") AS "PhotoCount"
        FROM "Users" u WHERE u."Id" = @user
        """;

    // Error and Retake rows do not use up a try. Newest first, small LIMIT: the rolling 24 h never holds many.
    public const string TryTimesSql = $"""
        SELECT "CreatedAt" AS "Value" FROM "FaceChecks"
        WHERE "UserId" = @user AND "CreatedAt" > now() - interval '24 hours'
          AND "State" NOT IN ('{FaceCheckStates.Error}', '{FaceCheckStates.Retake}')
        ORDER BY "CreatedAt" DESC LIMIT 20
        """;

    public const string FindByKeySql = """
        SELECT "Id", "State", "CreatedAt", NULL::varchar AS "Reason" FROM "FaceChecks" WHERE "UserId" = @user AND "IdempotencyKey" = @key
        """;

    public const string GetSql = """
        SELECT "Id", "State", "CreatedAt", "ReasonCode" AS "Reason" FROM "FaceChecks" WHERE "Id" = @id AND "UserId" = @user
        """;

    public const string LastSql = """
        SELECT "Id", "State", "CreatedAt", "ReasonCode" AS "Reason" FROM "FaceChecks" WHERE "UserId" = @user ORDER BY "CreatedAt" DESC LIMIT 1
        """;

    public const string InsertQueuedSql = $"""
        WITH locked AS (
            SELECT 1 FROM "Users" WHERE "Id" = @user AND "FaceStatus" IN ('{FaceStatuses.None}', '{FaceStatuses.Rejected}') FOR UPDATE),
        ins AS (
            INSERT INTO "FaceChecks" ("Id", "UserId", "CreatedAt", "State", "IdempotencyKey", "Challenge", "ModelVersion", "PhotoCount", "FrameCount",
                                      "DuplicateFlag", "DeviceHash", "Latitude", "Longitude", "AccuracyM", "MockLocation", "FramePaths", "FramesExpireAt")
            SELECT @id, @user, now(), '{FaceCheckStates.Queued}', @key, @challenge, @model, @photos, @frames,
                   false, @device, @lat, @lon, @accuracy, @mock, @paths, @expires
            WHERE EXISTS (SELECT 1 FROM locked)
            ON CONFLICT ("UserId", "IdempotencyKey") DO NOTHING
            RETURNING "Id"),
        moved AS (
            UPDATE "Users" SET "FaceStatus" = '{FaceStatuses.Checking}'
            WHERE "Id" = @user AND EXISTS (SELECT 1 FROM ins) AND "FaceStatus" IN ('{FaceStatuses.None}', '{FaceStatuses.Rejected}')
            RETURNING 1)
        SELECT "Id" AS "Value" FROM ins
        """;

    // Capped scan of the partial index: the answer is only compared with QueueMax.
    public const string QueuedCountSql = $"""
        SELECT count(*)::int AS "Value" FROM (
            SELECT 1 FROM "FaceChecks" WHERE "State" = '{FaceCheckStates.Queued}' LIMIT @cap) q
        """;
}
