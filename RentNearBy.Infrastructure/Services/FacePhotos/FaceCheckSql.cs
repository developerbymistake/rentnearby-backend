using RentNearBy.Core.Models;

namespace RentNearBy.Infrastructure.Services.FacePhotos;

public static class FaceCheckSql
{
    public const string ClearSensitiveSet = """
        "FramePaths" = ARRAY[]::text[], "FramesExpireAt" = NULL, "Latitude" = NULL, "Longitude" = NULL, "AccuracyM" = NULL, "MockLocation" = NULL, "IpCity" = NULL,
        "Embedding" = NULL, "MatchScore" = NULL, "SpoofScore" = NULL, "ChallengePassed" = NULL, "DuplicateFlag" = false, "DuplicateOfUserId" = NULL,
        "DeviceHash" = NULL, "IntegritySummary" = NULL,
        "PhotoIds" = ARRAY[]::uuid[], "NoFacePhotoIds" = ARRAY[]::uuid[], "NoMatchPhotoIds" = ARRAY[]::uuid[], "Protrusion" = NULL, "LandmarkMismatch" = false
        """;

    private const string EmptyArray = "ARRAY[]::text[]";

    private const string EnqueueFacePaths = $"""
        INSERT INTO "CloudinaryDeletions" ("Path", "DeliveryType", "Account", "Attempts", "NextAttemptAt", "CreatedAt")
        """;

    // The ONLY sanctioned way to end a Running attempt as AutoRejected or Error: guarded on Running and the claim's Attempt, clears everything sensitive and queues
    // the frame paths in the same statement (ck_facechecks_rejected_clean would refuse any other UPDATE to AutoRejected). Returns 1 when it moved, 0 when it was not Running that claim.
    public const string FinishRejectedSql = $"""
        WITH cur AS (
            SELECT "Id", "FramePaths" FROM "FaceChecks" WHERE "Id" = @id AND "State" = '{FaceCheckStates.Running}' AND "Attempt" = @attempt FOR UPDATE),
        moved AS (
            UPDATE "FaceChecks" f SET "State" = @state, "ReasonCode" = @reason, "FinishedAt" = now(), {ClearSensitiveSet}
            FROM cur WHERE f."Id" = cur."Id" AND f."State" = '{FaceCheckStates.Running}' AND f."Attempt" = @attempt RETURNING f."Id"),
        queued AS (
            {EnqueueFacePaths}
            SELECT DISTINCT p, '{CloudinaryDeliveryTypes.Authenticated}', '{CloudinaryAccounts.Face}', 0, now(), now()
            FROM cur CROSS JOIN LATERAL unnest(cur."FramePaths") AS p
            WHERE EXISTS (SELECT 1 FROM moved)
            RETURNING 1)
        SELECT count(*)::int AS "Value" FROM moved
        """;

    public const string SweepTerminalFramesSql = $"""
        WITH stale AS (
            SELECT "Id", "FramePaths" FROM "FaceChecks"
            WHERE cardinality("FramePaths") > 0
              AND "State" IN ('{FaceCheckStates.Approved}', '{FaceCheckStates.AdminRejected}', '{FaceCheckStates.Retake}', '{FaceCheckStates.Error}', '{FaceCheckStates.AutoRejected}')
              AND "CreatedAt" < now() - (@grace * interval '1 second')
            ORDER BY "CreatedAt" LIMIT @batch FOR UPDATE SKIP LOCKED),
        cleared AS (
            UPDATE "FaceChecks" f SET "FramePaths" = {EmptyArray} FROM stale WHERE f."Id" = stale."Id" RETURNING f."Id"),
        queued AS (
            {EnqueueFacePaths}
            SELECT DISTINCT p, '{CloudinaryDeliveryTypes.Authenticated}', '{CloudinaryAccounts.Face}', 0, now(), now()
            FROM stale CROSS JOIN LATERAL unnest(stale."FramePaths") AS p
            RETURNING 1)
        SELECT count(*)::int AS "Value" FROM cleared
        """;

    public const string ExpireAwaitingSql = $"""
        WITH due AS (
            SELECT "Id", "UserId", "FramePaths" FROM "FaceChecks"
            WHERE "State" = '{FaceCheckStates.AwaitingAdmin}' AND "FramesExpireAt" <= now()
            ORDER BY "FramesExpireAt" LIMIT @batch FOR UPDATE SKIP LOCKED),
        moved AS (
            UPDATE "FaceChecks" f SET "State" = '{FaceCheckStates.Retake}', "Decision" = 'Retake', "DecisionReason" = 'Expired', "DecidedAt" = now(), {ClearSensitiveSet}
            FROM due WHERE f."Id" = due."Id" AND f."State" = '{FaceCheckStates.AwaitingAdmin}' RETURNING f."Id", f."UserId"),
        queued AS (
            {EnqueueFacePaths}
            SELECT DISTINCT p, '{CloudinaryDeliveryTypes.Authenticated}', '{CloudinaryAccounts.Face}', 0, now(), now()
            FROM due CROSS JOIN LATERAL unnest(due."FramePaths") AS p
            WHERE EXISTS (SELECT 1 FROM moved WHERE moved."Id" = due."Id")
            RETURNING 1),
        reset AS (
            UPDATE "Users" u SET "FaceStatus" = '{FaceStatuses.None}' FROM moved
            WHERE u."Id" = moved."UserId" AND u."FaceStatus" = '{FaceStatuses.Review}' RETURNING u."Id")
        SELECT "UserId", "Id" AS "CheckId" FROM moved
        """;

    public const string PurgeTinyRowsSql = $"""
        DELETE FROM "FaceChecks" WHERE "Id" IN (
            SELECT "Id" FROM "FaceChecks"
            WHERE "State" IN ('{FaceCheckStates.AutoRejected}', '{FaceCheckStates.Error}', '{FaceCheckStates.AdminRejected}', '{FaceCheckStates.Retake}')
              AND "CreatedAt" < @cutoff AND cardinality("FramePaths") = 0
            ORDER BY "CreatedAt" LIMIT @batch FOR UPDATE SKIP LOCKED)
        """;

    public const string EnqueueUserFaceAssetsSql = $"""
        {EnqueueFacePaths}
        SELECT DISTINCT a.p, '{CloudinaryDeliveryTypes.Authenticated}', '{CloudinaryAccounts.Face}', 0, now() + (@delay * interval '1 second'), now() FROM (
            SELECT unnest("FramePaths") AS p FROM "FaceChecks" WHERE "UserId" = @user
            UNION ALL
            SELECT "SelfiePath" FROM "FaceVerifications" WHERE "UserId" = @user AND "SelfiePath" IS NOT NULL) a
        RETURNING "Id", "Path"
        """;

    public const string ClaimDeletionsSql = $"""
        WITH due AS (
            SELECT "Id" FROM "CloudinaryDeletions"
            WHERE "DoneAt" IS NULL AND "Account" = '{CloudinaryAccounts.Face}' AND "DeliveryType" = '{CloudinaryDeliveryTypes.Authenticated}'
              AND "Attempts" < @maxAttempts AND "NextAttemptAt" <= now()
            ORDER BY "NextAttemptAt" LIMIT @batch FOR UPDATE SKIP LOCKED)
        UPDATE "CloudinaryDeletions" d SET "Attempts" = d."Attempts" + 1, "NextAttemptAt" = now() + (@lease * interval '1 second')
        FROM due WHERE d."Id" = due."Id"
        RETURNING d."Id", d."Path", d."Attempts"
        """;

    public const string CloseExpiredDeletionsSql = $"""
        UPDATE "CloudinaryDeletions" SET "DoneAt" = now(), "LastError" = 'lease expired'
        WHERE "DoneAt" IS NULL AND "Account" = '{CloudinaryAccounts.Face}' AND "DeliveryType" = '{CloudinaryDeliveryTypes.Authenticated}'
          AND "Attempts" >= @maxAttempts AND "NextAttemptAt" <= now()
        RETURNING "Id" AS "Value"
        """;
}
