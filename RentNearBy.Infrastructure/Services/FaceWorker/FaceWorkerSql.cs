using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

public static class FaceWorkerSql
{
    public const string ClaimSql = $"""
        WITH next AS (
            SELECT "Id" FROM "FaceChecks" WHERE "State" = '{FaceCheckStates.Queued}' AND ("NotBefore" IS NULL OR "NotBefore" <= now())
            ORDER BY "CreatedAt", "Id" LIMIT 1 FOR UPDATE SKIP LOCKED)
        UPDATE "FaceChecks" f SET "State" = '{FaceCheckStates.Running}', "StartedAt" = now(), "NotBefore" = NULL, "Attempt" = f."Attempt" + 1
        FROM next WHERE f."Id" = next."Id" AND f."State" = '{FaceCheckStates.Queued}'
        RETURNING f."Id", f."UserId", f."IdempotencyKey", f."Challenge", f."PhotoCount", f."FrameCount", f."FramePaths", f."DeviceHash",
                  f."Latitude", f."Longitude", f."AccuracyM", f."MockLocation", f."Attempt", f."CreatedAt"
        """;

    public const string PassSql = $"""
        WITH cur AS (
            SELECT "Id", "FramePaths" FROM "FaceChecks" WHERE "Id" = @id AND "State" = '{FaceCheckStates.Running}' AND "Attempt" = @attempt FOR UPDATE),
        moved AS (
            UPDATE "FaceChecks" f SET "State" = '{FaceCheckStates.AwaitingAdmin}', "ReasonCode" = NULL, "FinishedAt" = now(), "ModelVersion" = @model,
                "MatchScore" = @match, "SpoofScore" = @spoof, "ChallengePassed" = @challenge, "IntegritySummary" = @integrity,
                "DuplicateFlag" = @duplicate, "DuplicateOfUserId" = @duplicateOf, "Embedding" = @embedding,
                "PhotoIds" = @photoIds, "NoFacePhotoIds" = @noFace, "NoMatchPhotoIds" = @noMatch, "Protrusion" = @protrusion, "LandmarkMismatch" = @mismatch,
                "FramePaths" = ARRAY(SELECT k FROM unnest(@keep) WITH ORDINALITY AS u(k, n) WHERE k = ANY(cur."FramePaths") ORDER BY n),
                "FramesExpireAt" = now() + (@reviewSeconds * interval '1 second')
            FROM cur WHERE f."Id" = cur."Id" AND f."State" = '{FaceCheckStates.Running}' AND f."Attempt" = @attempt RETURNING f."Id", f."UserId"),
        queued AS (
            INSERT INTO "CloudinaryDeletions" ("Path", "DeliveryType", "Account", "Attempts", "NextAttemptAt", "CreatedAt")
            SELECT DISTINCT p, '{CloudinaryDeliveryTypes.Authenticated}', '{CloudinaryAccounts.Face}', 0, now(), now()
            FROM cur CROSS JOIN LATERAL unnest(cur."FramePaths") AS p
            WHERE EXISTS (SELECT 1 FROM moved) AND NOT (p = ANY(@keep))
            RETURNING 1),
        reset AS (
            UPDATE "Users" u SET "FaceStatus" = '{FaceStatuses.Review}'
            FROM moved WHERE u."Id" = moved."UserId" AND u."FaceStatus" = '{FaceStatuses.Checking}' RETURNING u."Id")
        SELECT count(*)::int AS "Value" FROM moved
        """;

    public const string SetModelVersionSql = $"""
        UPDATE "FaceChecks" SET "ModelVersion" = @model WHERE "Id" = @id AND "State" = '{FaceCheckStates.Running}' AND "Attempt" = @attempt
        """;

    public const string ResetUserSql = $"""
        UPDATE "Users" SET "FaceStatus" = @status WHERE "Id" = @user AND "FaceStatus" = '{FaceStatuses.Checking}'
        """;

    public const string RequeueSql = $"""
        UPDATE "FaceChecks" SET "State" = '{FaceCheckStates.Queued}', "StartedAt" = NULL, "Attempt" = "Attempt" - @refund,
            "NotBefore" = CASE WHEN @refund = 0 THEN now() + (@delaySeconds * "Attempt" * interval '1 second') ELSE NULL END
        WHERE "Id" = @id AND "State" = '{FaceCheckStates.Running}' AND "Attempt" = @attempt AND ("Attempt" - @refund) < @maxAttempts
        RETURNING "Id" AS "Value"
        """;

    public const string RequeueStaleSql = $"""
        UPDATE "FaceChecks" SET "State" = '{FaceCheckStates.Queued}', "StartedAt" = NULL, "NotBefore" = NULL
        WHERE "Id" IN (
            SELECT "Id" FROM "FaceChecks"
            WHERE "State" = '{FaceCheckStates.Running}' AND "StartedAt" < now() - (@timeout * interval '1 second') AND "Attempt" < @maxAttempts
            ORDER BY "StartedAt" LIMIT @batch FOR UPDATE SKIP LOCKED)
          AND "State" = '{FaceCheckStates.Running}'
        RETURNING "Id" AS "Value"
        """;

    public const string ExpireQueuedSql = $"""
        WITH due AS (
            SELECT "Id", "FramePaths" FROM "FaceChecks"
            WHERE "State" = '{FaceCheckStates.Queued}' AND "Attempt" = 0 AND "CreatedAt" < now() - (@maxAge * interval '1 second')
            ORDER BY "CreatedAt", "Id" LIMIT @batch FOR UPDATE SKIP LOCKED),
        moved AS (
            UPDATE "FaceChecks" f SET "State" = '{FaceCheckStates.Error}', "ReasonCode" = '{FaceReasonCodes.Error}', "FinishedAt" = now(), "NotBefore" = NULL, {FaceCheckSql.ClearSensitiveSet}
            FROM due WHERE f."Id" = due."Id" AND f."State" = '{FaceCheckStates.Queued}' RETURNING f."Id", f."UserId", f."IdempotencyKey", f."Attempt"),
        queued AS (
            INSERT INTO "CloudinaryDeletions" ("Path", "DeliveryType", "Account", "Attempts", "NextAttemptAt", "CreatedAt")
            SELECT DISTINCT p, '{CloudinaryDeliveryTypes.Authenticated}', '{CloudinaryAccounts.Face}', 0, now(), now()
            FROM due CROSS JOIN LATERAL unnest(due."FramePaths") AS p
            WHERE due."Id" IN (SELECT "Id" FROM moved)
            RETURNING 1),
        reset AS (
            UPDATE "Users" u SET "FaceStatus" = '{FaceStatuses.None}'
            FROM moved WHERE u."Id" = moved."UserId" AND u."FaceStatus" = '{FaceStatuses.Checking}' RETURNING u."Id")
        SELECT "Id", "UserId", "IdempotencyKey", "Attempt" FROM moved
        """;

    public const string StaleDeadSql = $"""
        SELECT "Id", "UserId", "IdempotencyKey", "Attempt" FROM "FaceChecks"
        WHERE "State" = '{FaceCheckStates.Running}' AND "StartedAt" < now() - (@timeout * interval '1 second') AND "Attempt" >= @maxAttempts
        ORDER BY "StartedAt" LIMIT @batch
        """;

    public const string StatsSql = $"""
        SELECT (SELECT count(*)::int FROM (SELECT 1 FROM "FaceChecks" WHERE "State" = '{FaceCheckStates.Queued}' LIMIT @cap) q) AS "Queued",
               (SELECT count(*)::int FROM "FaceChecks" WHERE "State" = '{FaceCheckStates.Running}') AS "Running",
               (SELECT COALESCE(extract(epoch FROM now() - min("CreatedAt"))::int, 0) FROM "FaceChecks" WHERE "State" = '{FaceCheckStates.Queued}') AS "OldestQueuedSeconds"
        """;
}
