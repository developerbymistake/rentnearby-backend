using RentNearBy.Core.Models;

namespace RentNearBy.Infrastructure.Services.FaceStages;

public static class FaceStageSql
{
    // Capped: the admin push only needs "how many".
    public const string WaitingCountSql = $"""
        SELECT count(*)::int AS "Value" FROM (SELECT 1 FROM "FaceChecks" WHERE "State" = '{FaceCheckStates.AwaitingAdmin}' LIMIT 999) w
        """;

    // When the newest waiting check passed the automatic step (ix_facechecks_review holds only waiting rows).
    public const string NewestWaitingSql = $"""
        SELECT max("FinishedAt") AS "Value" FROM "FaceChecks" WHERE "State" = '{FaceCheckStates.AwaitingAdmin}'
        """;

    public const string EmbeddingsSql = $"""
        SELECT "UserId", "Embedding", "Model" FROM (
            SELECT "UserId", "Embedding", "EmbeddingModel" AS "Model", 0 AS "Rank" FROM "FaceVerifications"
            UNION ALL
            SELECT "UserId", "Embedding", "ModelVersion" AS "Model", 1 AS "Rank" FROM "FaceChecks"
            WHERE "State" = '{FaceCheckStates.AwaitingAdmin}' AND "Embedding" IS NOT NULL) v
        ORDER BY "Rank", "UserId"
        LIMIT @max
        """;
}
