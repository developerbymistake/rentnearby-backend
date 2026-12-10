using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Infrastructure.Services.FaceAdmin;

public static class FaceAdminSql
{
    private const string Awaiting = $"\"State\" = '{FaceCheckStates.AwaitingAdmin}'";

    private const string ListColumns = """
        c."Id", c."UserId", COALESCE(u."Name", '') AS "Name", p."HomeCityName" AS "HomeCity", c."State", c."Decision", c."CreatedAt", c."DecidedAt",
        c."DuplicateFlag", c."MockLocation", c."MatchScore",
        (cardinality(c."NoFacePhotoIds") + cardinality(c."NoMatchPhotoIds") > 0) AS "PhotoMismatch", c."Protrusion", c."LandmarkMismatch"
        """;

    private const string ListFrom = """
        FROM "FaceChecks" c JOIN "Users" u ON u."Id" = c."UserId" LEFT JOIN "UserProfiles" p ON p."UserId" = c."UserId"
        """;

    // Oldest first, row-value keyset after (CreatedAt, Id). No image column, no embedding, no device hash in the list.
    public const string PendingFirstSql = $"""
        SELECT {ListColumns} {ListFrom}
        WHERE c.{Awaiting}
        ORDER BY c."CreatedAt", c."Id" LIMIT @take
        """;

    public const string PendingAfterSql = $"""
        SELECT {ListColumns} {ListFrom}
        WHERE c.{Awaiting} AND (c."CreatedAt", c."Id") > (@at, @id)
        ORDER BY c."CreatedAt", c."Id" LIMIT @take
        """;

    private const string DoneStates = $"c.\"State\" IN ('{FaceCheckStates.Approved}', '{FaceCheckStates.AdminRejected}', '{FaceCheckStates.Retake}') AND c.\"DecidedAt\" > now() - (@days * interval '1 day')";

    public const string DoneFirstSql = $"""
        SELECT {ListColumns} {ListFrom}
        WHERE {DoneStates}
        ORDER BY c."DecidedAt" DESC, c."Id" DESC LIMIT @take
        """;

    public const string DoneAfterSql = $"""
        SELECT {ListColumns} {ListFrom}
        WHERE {DoneStates} AND (c."DecidedAt", c."Id") < (@at, @id)
        ORDER BY c."DecidedAt" DESC, c."Id" DESC LIMIT @take
        """;

    public const string DetailSql = """
        SELECT c."Id", c."UserId", COALESCE(u."Name", '') AS "Name", p."HomeCityName" AS "HomeCity", c."State", c."Decision", c."DecisionReason",
               c."CreatedAt", c."FinishedAt", c."DecidedAt", c."MatchScore", c."SpoofScore", c."Challenge", c."ChallengePassed", c."IntegritySummary",
               c."ModelVersion", c."DuplicateFlag", c."DuplicateOfUserId", c."DeviceHash", c."Latitude", c."Longitude", c."AccuracyM", c."MockLocation",
               c."IpCity", c."FramePaths", c."PhotoIds", c."NoFacePhotoIds", c."NoMatchPhotoIds", c."Protrusion", c."LandmarkMismatch"
        FROM "FaceChecks" c JOIN "Users" u ON u."Id" = c."UserId" LEFT JOIN "UserProfiles" p ON p."UserId" = c."UserId"
        WHERE c."Id" = @id
        """;

    public const string ProfilePhotosSql = """
        SELECT "Id", "PhotoUrl" FROM "UserPhotos" WHERE "UserId" = @user ORDER BY "Position"
        """;

    // Approval holds the user row (the lock every photo change takes) before it reads the photos.
    public const string LockUserSql = """
        SELECT "Id" AS "Value" FROM "Users" WHERE "Id" = @user FOR UPDATE
        """;

    // The admin saw the compared photos; one added after the check still has to be compared.
    public const string MarkRecheckSql = """
        UPDATE "UserPhotos" p SET "FaceRecheckDue" = NOT (p."Id" = ANY(c."PhotoIds"))
        FROM "FaceChecks" c WHERE c."Id" = @id AND p."UserId" = c."UserId"
        """;

    // Other accounts that verified or wait with the same device hash, plus this one. FaceVerifications.DeviceHash has no index: detail only, never per list row.
    public const string DeviceAccountsSql = $"""
        SELECT count(DISTINCT x."UserId")::int AS "Value" FROM (
            SELECT "UserId" FROM "FaceVerifications" WHERE "DeviceHash" = @device
            UNION
            SELECT "UserId" FROM "FaceChecks" WHERE {Awaiting} AND "DeviceHash" = @device) x
        """;

    public const string TriesTodaySql = $"""
        SELECT count(*)::int AS "Value" FROM "FaceChecks"
        WHERE "UserId" = @user AND "CreatedAt" > now() - interval '24 hours' AND "State" NOT IN ('{FaceCheckStates.Error}', '{FaceCheckStates.Retake}')
        """;

    public const string DuplicateSql = $"""
        SELECT u."Id" AS "UserId", COALESCE(u."Name", '') AS "Name", u."PhoneNumber", (u."FaceStatus" = '{FaceStatuses.Verified}') AS "Verified"
        FROM "Users" u WHERE u."Id" = @user
        """;

    private const string EnqueuePaths = $"""
        INSERT INTO "CloudinaryDeletions" ("Path", "DeliveryType", "Account", "Attempts", "NextAttemptAt", "CreatedAt")
        """;

    public const string ApproveSql = $"""
        WITH cur AS (
            SELECT c."Id", c."UserId", c."IdempotencyKey", c."FramePaths", c."MatchScore", c."SpoofScore", c."Challenge", c."IntegritySummary", c."DeviceHash",
                   c."Latitude", c."Longitude", c."AccuracyM", c."MockLocation", c."IpCity", c."Embedding", c."ModelVersion"
            FROM "FaceChecks" c JOIN "Users" u ON u."Id" = c."UserId"
            WHERE c."Id" = @id AND c.{Awaiting} AND c."Embedding" IS NOT NULL AND u."FaceStatus" = '{FaceStatuses.Review}'
            FOR UPDATE OF c, u),
        moved AS (
            UPDATE "FaceChecks" f SET "State" = '{FaceCheckStates.Approved}', "Decision" = 'Approved', "DecisionReason" = NULL, "DecidedByAdminId" = @admin, "DecidedAt" = now(),
                "FramePaths" = ARRAY[]::text[], "FramesExpireAt" = NULL, "Embedding" = NULL
            FROM cur WHERE f."Id" = cur."Id" AND f."State" = '{FaceCheckStates.AwaitingAdmin}' RETURNING f."Id"),
        queued AS (
            {EnqueuePaths}
            SELECT DISTINCT p, '{CloudinaryDeliveryTypes.Authenticated}', '{CloudinaryAccounts.Face}', 0, now(), now()
            FROM (
                SELECT unnest(cur."FramePaths") AS p FROM cur
                UNION ALL
                SELECT old."SelfiePath" FROM "FaceVerifications" old JOIN cur ON cur."UserId" = old."UserId"
                WHERE old."SelfiePath" IS NOT NULL AND old."SelfiePath" IS DISTINCT FROM @selfie) q
            WHERE EXISTS (SELECT 1 FROM moved)
            RETURNING 1),
        ver AS (
            INSERT INTO "FaceVerifications" ("UserId", "CheckId", "VerifiedAt", "ApprovedByAdminId", "MatchScore", "SpoofScore", "ChallengeResult", "IntegritySummary", "DeviceHash",
                "Latitude", "Longitude", "AccuracyM", "MockLocation", "IpCity", "Embedding", "EmbeddingModel", "SelfiePath", "SelfieModelVersion")
            SELECT cur."UserId", cur."Id", now(), @admin, COALESCE(cur."MatchScore", 0), COALESCE(cur."SpoofScore", 0), cur."Challenge", COALESCE(cur."IntegritySummary", ''),
                COALESCE(cur."DeviceHash", ''), round(cur."Latitude"::numeric, 2)::real, round(cur."Longitude"::numeric, 2)::real, COALESCE(cur."AccuracyM", 0),
                COALESCE(cur."MockLocation", false), cur."IpCity", cur."Embedding", @embeddingModel, @selfie, cur."ModelVersion"
            FROM cur WHERE EXISTS (SELECT 1 FROM moved)
            ON CONFLICT ("UserId") DO UPDATE SET "CheckId" = EXCLUDED."CheckId", "VerifiedAt" = EXCLUDED."VerifiedAt", "ApprovedByAdminId" = EXCLUDED."ApprovedByAdminId",
                "MatchScore" = EXCLUDED."MatchScore", "SpoofScore" = EXCLUDED."SpoofScore", "ChallengeResult" = EXCLUDED."ChallengeResult", "IntegritySummary" = EXCLUDED."IntegritySummary",
                "DeviceHash" = EXCLUDED."DeviceHash", "Latitude" = EXCLUDED."Latitude", "Longitude" = EXCLUDED."Longitude", "AccuracyM" = EXCLUDED."AccuracyM",
                "MockLocation" = EXCLUDED."MockLocation", "IpCity" = EXCLUDED."IpCity", "Embedding" = EXCLUDED."Embedding", "EmbeddingModel" = EXCLUDED."EmbeddingModel",
                "SelfiePath" = EXCLUDED."SelfiePath", "SelfieModelVersion" = EXCLUDED."SelfieModelVersion"
            RETURNING "UserId"),
        verified AS (
            UPDATE "Users" u SET "FaceStatus" = '{FaceStatuses.Verified}', "FaceVerifiedAt" = now()
            FROM cur WHERE u."Id" = cur."UserId" AND u."FaceStatus" = '{FaceStatuses.Review}' AND EXISTS (SELECT 1 FROM moved) RETURNING u."Id")
        SELECT cur."UserId", cur."IdempotencyKey", cur."ModelVersion" FROM cur WHERE EXISTS (SELECT 1 FROM moved)
        """;

    public const string ApproveFactsSql = $"""
        SELECT c."UserId", c."FramePaths", c."ModelVersion" FROM "FaceChecks" c
        WHERE c."Id" = @id AND c.{Awaiting} AND c."Embedding" IS NOT NULL
        """;

    private static string Decide(string state, string decision, string userStatus) => $"""
        WITH cur AS (
            SELECT c."Id", c."UserId", c."IdempotencyKey", c."FramePaths" FROM "FaceChecks" c JOIN "Users" u ON u."Id" = c."UserId"
            WHERE c."Id" = @id AND c.{Awaiting} AND u."FaceStatus" = '{FaceStatuses.Review}'
            FOR UPDATE OF c, u),
        moved AS (
            UPDATE "FaceChecks" f SET "State" = '{state}', "Decision" = '{decision}', "DecisionReason" = @reason, "DecidedByAdminId" = @admin, "DecidedAt" = now(),
                "FinishedAt" = COALESCE("FinishedAt", now()), {FaceCheckSql.ClearSensitiveSet}
            FROM cur WHERE f."Id" = cur."Id" AND f."State" = '{FaceCheckStates.AwaitingAdmin}' RETURNING f."Id"),
        queued AS (
            {EnqueuePaths}
            SELECT DISTINCT p, '{CloudinaryDeliveryTypes.Authenticated}', '{CloudinaryAccounts.Face}', 0, now(), now()
            FROM cur CROSS JOIN LATERAL unnest(cur."FramePaths") AS p
            WHERE EXISTS (SELECT 1 FROM moved)
            RETURNING 1),
        reset AS (
            UPDATE "Users" u SET "FaceStatus" = '{userStatus}'
            FROM cur WHERE u."Id" = cur."UserId" AND u."FaceStatus" = '{FaceStatuses.Review}' AND EXISTS (SELECT 1 FROM moved) RETURNING u."Id")
        SELECT cur."UserId", cur."IdempotencyKey", '' AS "ModelVersion" FROM cur WHERE EXISTS (SELECT 1 FROM moved)
        """;

    public static readonly string RejectSql = Decide(FaceCheckStates.AdminRejected, "Rejected", FaceStatuses.Rejected);

    public static readonly string RetakeSql = Decide(FaceCheckStates.Retake, "Retake", FaceStatuses.None);

    public const string DismissSql = $"""
        UPDATE "FaceChecks" SET "DuplicateFlag" = false, "DuplicateOfUserId" = NULL
        WHERE "Id" = @id AND {Awaiting} AND "DuplicateFlag"
        RETURNING "Id" AS "Value"
        """;

    public const string UserFaceSql = """
        SELECT u."FaceStatus", u."FaceVerifiedAt", v."ApprovedByAdminId", a."Name" AS "ApprovedByName",
               (v."UserId" IS NOT NULL) AS "HasRecord", (v."SelfiePath" IS NOT NULL) AS "HasSelfie"
        FROM "Users" u LEFT JOIN "FaceVerifications" v ON v."UserId" = u."Id" LEFT JOIN "Admins" a ON a."Id" = v."ApprovedByAdminId"
        WHERE u."Id" = @user
        """;

    public const string SelfiePathSql = """
        SELECT "SelfiePath" AS "Value" FROM "FaceVerifications" WHERE "UserId" = @user AND "SelfiePath" IS NOT NULL
        """;

    public const string StateSql = """
        SELECT "State" AS "Value" FROM "FaceChecks" WHERE "Id" = @id
        """;

    public const string UserExistsSql = """
        SELECT "Id" AS "Value" FROM "Users" WHERE "Id" = @user
        """;

    public const string ReembedCandidatesSql = """
        SELECT "UserId", "SelfiePath", "EmbeddingModel" FROM "FaceVerifications"
        WHERE "SelfiePath" IS NOT NULL AND "EmbeddingModel" <> @current AND "UserId" > @after
        ORDER BY "UserId" LIMIT @batch
        """;

    public const string ReembedUpdateSql = """
        UPDATE "FaceVerifications" SET "Embedding" = @embedding, "EmbeddingModel" = @current, "SelfieModelVersion" = @version
        WHERE "UserId" = @user AND "EmbeddingModel" = @old
        """;
}
