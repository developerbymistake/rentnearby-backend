using RentNearBy.Infrastructure.Services.FaceApi;

namespace RentNearBy.Tests.FaceApi;

// BE-13/14/15 (SQL text only; the statements run on staging, never on local Postgres): guards, idempotency, caps.
public class FaceApiSqlTests
{
    [Fact]
    public void InsertQueued_IsOneGuardedIdempotentStatement()
    {
        var sql = FaceApiSql.InsertQueuedSql;
        Assert.Contains("INSERT INTO \"FaceChecks\"", sql);
        Assert.Contains("ON CONFLICT (\"UserId\", \"IdempotencyKey\") DO NOTHING", sql);
        Assert.Contains("'Queued'", sql);
        // The user may only start from None or Rejected, and moves to Checking in the same statement.
        Assert.Contains("\"FaceStatus\" IN ('None', 'Rejected')", sql);
        Assert.Contains("UPDATE \"Users\" SET \"FaceStatus\" = 'Checking'", sql);
        Assert.Contains("EXISTS (SELECT 1 FROM ins)", sql);
    }

    [Fact]
    public void InsertQueued_ListsEveryColumnWithoutADefault_AndNoSecrets()
    {
        var sql = FaceApiSql.InsertQueuedSql;
        foreach (var column in new[] { "Id", "UserId", "State", "IdempotencyKey", "Challenge", "ModelVersion", "PhotoCount", "FrameCount", "FramePaths", "FramesExpireAt", "DuplicateFlag" })
            Assert.Contains($"\"{column}\"", sql);
        foreach (var forbidden in new[] { "IntegritySummary", "Embedding", "MatchScore", "SpoofScore", "Token", "Landmark" })
            Assert.DoesNotContain(forbidden, sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryTimes_SkipsErrorAndRetake_AndStaysInTheIndex()
    {
        var sql = FaceApiSql.TryTimesSql;
        Assert.Contains("\"State\" NOT IN ('Error', 'Retake')", sql);
        Assert.Contains("interval '24 hours'", sql);
        Assert.Contains("\"UserId\" = @user", sql);
        Assert.Contains("LIMIT", sql);
    }

    [Fact]
    public void QueueCount_IsCappedAndUsesTheQueuedPredicate()
    {
        Assert.Contains("\"State\" = 'Queued'", FaceApiSql.QueuedCountSql);
        Assert.Contains("LIMIT @cap", FaceApiSql.QueuedCountSql);
    }

    [Fact]
    public void Reads_AreScopedToTheCaller()
    {
        Assert.Contains("\"UserId\" = @user", FaceApiSql.FindByKeySql);
        Assert.Contains("\"UserId\" = @user", FaceApiSql.GetSql);
        Assert.Contains("\"UserId\" = @user", FaceApiSql.LastSql);
        Assert.Contains("\"Id\" = @user", FaceApiSql.FactsSql);
        Assert.DoesNotContain("ReasonCode", FaceApiSql.FindByKeySql + FaceApiSql.FactsSql);
        Assert.Contains("\"ReasonCode\" AS \"Reason\"", FaceApiSql.GetSql);
        Assert.Contains("\"ReasonCode\" AS \"Reason\"", FaceApiSql.LastSql);
    }

    [Fact]
    public void TheIdempotencyColumn_HasItsUniqueIndex()
    {
        var model = File.ReadAllText(Path.Combine(RepoRoot(), "RentNearBy.Infrastructure", "Data", "FaceFeatureModel.cs"));
        Assert.Contains("\"ux_facechecks_user_key\"", model);
        Assert.Contains("x.IdempotencyKey).HasMaxLength(80).IsRequired()", model);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "RentNearBy.Infrastructure"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
}
