using RentNearBy.Infrastructure.Services.FacePhotos;
using RentNearBy.Infrastructure.Services.FaceWorker;

namespace RentNearBy.Tests.FaceWorker;

public class FaceWorkerSqlTests
{
    private static readonly string[] Moves =
        [FaceWorkerSql.PassSql, FaceWorkerSql.SetModelVersionSql, FaceWorkerSql.RequeueSql, FaceWorkerSql.RequeueStaleSql, FaceWorkerSql.StaleDeadSql, FaceCheckSql.FinishRejectedSql];

    [Fact]
    public void Claim_takes_the_oldest_Queued_row_skipping_rows_another_worker_holds()
    {
        var sql = FaceWorkerSql.ClaimSql;
        Assert.Contains("FOR UPDATE SKIP LOCKED", sql);
        Assert.Contains("WHERE \"State\" = 'Queued'", sql);
        Assert.Contains("ORDER BY \"CreatedAt\", \"Id\" LIMIT 1", sql);
        Assert.Contains("SET \"State\" = 'Running'", sql);
        Assert.Contains("\"StartedAt\" = now()", sql);
        Assert.Contains("\"Attempt\" = f.\"Attempt\" + 1", sql);
        Assert.Contains("f.\"State\" = 'Queued'", sql);
        Assert.Contains("RETURNING", sql);
    }

    [Fact]
    public void Every_move_out_of_Running_is_guarded_on_Running()
    {
        foreach (var sql in Moves) Assert.Contains("\"State\" = 'Running'", sql);
        Assert.Contains("f.\"State\" = 'Running'", FaceWorkerSql.PassSql);
        Assert.Contains("f.\"State\" = 'Running'", FaceCheckSql.FinishRejectedSql);
    }

    [Fact]
    public void Only_the_shared_reject_statement_ends_a_check_without_a_pass()
    {
        foreach (var sql in new[] { FaceWorkerSql.PassSql, FaceWorkerSql.RequeueSql, FaceWorkerSql.RequeueStaleSql, FaceWorkerSql.SetModelVersionSql, FaceWorkerSql.ResetUserSql })
        {
            Assert.DoesNotContain("'AutoRejected'", sql);
            Assert.DoesNotContain("'Error'", sql);
        }
        Assert.Contains(FaceCheckSql.ClearSensitiveSet, FaceCheckSql.FinishRejectedSql);
    }

    [Fact]
    public void A_pass_moves_the_user_to_Review_and_queues_only_the_frames_it_does_not_keep()
    {
        var sql = FaceWorkerSql.PassSql;
        Assert.Contains("SET \"State\" = 'AwaitingAdmin'", sql);
        Assert.Contains("SET \"FaceStatus\" = 'Review'", sql);
        Assert.Contains("u.\"FaceStatus\" = 'Checking'", sql);
        Assert.Contains("FROM unnest(@keep) WITH ORDINALITY AS u(k, n) WHERE k = ANY(cur.\"FramePaths\") ORDER BY n", sql);
        Assert.Contains("NOT (p = ANY(@keep))", sql);
        Assert.Contains("INSERT INTO \"CloudinaryDeletions\"", sql);
        Assert.Contains("EXISTS (SELECT 1 FROM moved)", sql);
        Assert.Contains("\"FramesExpireAt\" = now() + (@reviewSeconds * interval '1 second')", sql);
        Assert.Contains("\"ReasonCode\" = NULL", sql);
    }

    [Fact]
    public void The_user_only_leaves_Checking()
    {
        Assert.Contains("\"FaceStatus\" = 'Checking'", FaceWorkerSql.ResetUserSql);
        Assert.Contains("\"Id\" = @user", FaceWorkerSql.ResetUserSql);
    }

    [Fact]
    public void Requeue_stops_at_MaxAttempts_and_a_refund_gives_the_claim_back()
    {
        var sql = FaceWorkerSql.RequeueSql;
        Assert.Contains("SET \"State\" = 'Queued'", sql);
        Assert.Contains("\"StartedAt\" = NULL", sql);
        Assert.Contains("\"Attempt\" = \"Attempt\" - @refund", sql);
        Assert.Contains("(\"Attempt\" - @refund) < @maxAttempts", sql);
    }

    [Fact]
    public void The_stale_statements_split_on_Attempt_and_read_the_Running_index()
    {
        Assert.Contains("\"Attempt\" < @maxAttempts", FaceWorkerSql.RequeueStaleSql);
        Assert.Contains("\"Attempt\" >= @maxAttempts", FaceWorkerSql.StaleDeadSql);
        foreach (var sql in new[] { FaceWorkerSql.RequeueStaleSql, FaceWorkerSql.StaleDeadSql })
        {
            Assert.Contains("\"StartedAt\" < now() - (@timeout * interval '1 second')", sql);
            Assert.Contains("LIMIT @batch", sql);
        }
        Assert.Contains("FOR UPDATE SKIP LOCKED", FaceWorkerSql.RequeueStaleSql);
    }

    [Fact]
    public void A_retry_waits_for_NotBefore_and_a_claim_or_a_given_back_claim_clears_it()
    {
        Assert.Contains("(\"NotBefore\" IS NULL OR \"NotBefore\" <= now())", FaceWorkerSql.ClaimSql);
        Assert.Contains("\"NotBefore\" = NULL", FaceWorkerSql.ClaimSql);
        Assert.Contains("WHEN @refund = 0 THEN now() + (@delaySeconds * \"Attempt\" * interval '1 second') ELSE NULL END", FaceWorkerSql.RequeueSql);
        Assert.Contains("\"NotBefore\" = NULL", FaceWorkerSql.RequeueStaleSql);
    }

    [Fact]
    public void An_unclaimed_Queued_row_ends_as_Error_with_everything_sensitive_cleared_frames_queued_and_the_user_released()
    {
        var sql = FaceWorkerSql.ExpireQueuedSql;
        Assert.Contains("\"State\" = 'Queued' AND \"Attempt\" = 0 AND \"CreatedAt\" < now() - (@maxAge * interval '1 second')", sql);
        Assert.Contains("FOR UPDATE SKIP LOCKED", sql);
        Assert.Contains("LIMIT @batch", sql);
        Assert.Contains("SET \"State\" = 'Error', \"ReasonCode\" = 'Error'", sql);
        Assert.Contains("f.\"State\" = 'Queued'", sql);
        Assert.Contains(FaceCheckSql.ClearSensitiveSet, sql);
        Assert.Contains("INSERT INTO \"CloudinaryDeletions\"", sql);
        Assert.Contains("SET \"FaceStatus\" = 'None'", sql);
        Assert.Contains("u.\"FaceStatus\" = 'Checking'", sql);
    }

    [Fact]
    public void Every_move_of_a_claimed_run_is_fenced_on_its_Attempt_and_the_sweeper_moves_are_not()
    {
        foreach (var sql in new[] { FaceWorkerSql.PassSql, FaceWorkerSql.SetModelVersionSql, FaceWorkerSql.RequeueSql, FaceCheckSql.FinishRejectedSql })
            Assert.Contains("\"Attempt\" = @attempt", sql);
        Assert.Contains("f.\"Attempt\" = @attempt", FaceWorkerSql.PassSql);
        Assert.Contains("f.\"Attempt\" = @attempt", FaceCheckSql.FinishRejectedSql);
        Assert.Contains("\"Attempt\" FROM \"FaceChecks\"", FaceWorkerSql.StaleDeadSql);
    }

    [Fact]
    public void The_stats_read_only_partial_indexes_and_are_capped()
    {
        var sql = FaceWorkerSql.StatsSql;
        Assert.Contains("LIMIT @cap", sql);
        Assert.Contains("\"State\" = 'Queued'", sql);
        Assert.Contains("\"State\" = 'Running'", sql);
    }

    [Fact]
    public void The_worker_statements_hold_no_secret_columns_in_a_result()
    {
        foreach (var sql in new[] { FaceWorkerSql.ClaimSql, FaceWorkerSql.StaleDeadSql, FaceWorkerSql.StatsSql })
        {
            Assert.DoesNotContain("Embedding", sql);
            Assert.DoesNotContain("IntegritySummary", sql);
        }
    }

    [Fact]
    public void A_user_is_Rejected_after_a_verdict_and_None_after_an_Error()
    {
        Assert.Equal("Rejected", FaceWorkStore.UserStatusAfter("AutoRejected"));
        Assert.Equal("None", FaceWorkStore.UserStatusAfter("Error"));
    }
}

// EF formats raw SQL with string.Format (a brace throws FormatException) and wraps a composed query in a subquery (a data-modifying WITH may not sit there).
public class FaceRawSqlSafetyTests
{
    private static IEnumerable<(string Name, string Sql)> Statements()
        => new[] { typeof(FaceWorkerSql), typeof(FaceCheckSql), typeof(RentNearBy.Infrastructure.Services.FaceApi.FaceApiSql) }
            .SelectMany(t => t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => ($"{t.Name}.{f.Name}", (string)f.GetRawConstantValue()!)));

    [Fact]
    public void No_face_statement_holds_a_brace()
    {
        var bad = Statements().Where(s => s.Sql.Contains('{') || s.Sql.Contains('}')).Select(s => s.Name).ToList();
        Assert.True(bad.Count == 0, "braces break EF's SQL formatting: " + string.Join(", ", bad));
        Assert.True(Statements().Count() >= 20);
    }

    private const string SingleRead = @"SqlQueryRaw<[^>]+>\(\s*(?:FaceCheckSql|FaceWorkerSql|FaceStageSql)\.\w+[^;]*?\.(?:SingleAsync|FirstAsync|SingleOrDefaultAsync|FirstOrDefaultAsync)\b";

    [Fact]
    public void The_scan_pattern_catches_the_old_shape_and_lets_the_list_read_through()
    {
        var old = "db.Database.SqlQueryRaw<int>(FaceCheckSql.FinishRejectedSql,\n new NpgsqlParameter(\"id\", x))\n .SingleAsync(ct);";
        Assert.Matches(SingleRead, old);
        Assert.DoesNotMatch(SingleRead, old.Replace("SingleAsync", "ToListAsync"));
    }

    [Fact]
    public void A_data_modifying_statement_is_never_read_through_Single_or_First()
    {
        var root = RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root();
        var bad = new[] { "RentNearBy.Infrastructure", "RentNearBy.Api" }
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(root, p), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"))
            .Where(f => Path.GetFileName(f).StartsWith("Face", StringComparison.Ordinal) || f.Contains($"{Path.DirectorySeparatorChar}FacePhotos{Path.DirectorySeparatorChar}") || f.Contains($"{Path.DirectorySeparatorChar}FaceWorker{Path.DirectorySeparatorChar}"))
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), SingleRead, System.Text.RegularExpressions.RegexOptions.Singleline)
                .Select(m => $"{Path.GetFileName(f)}: {m.Value[..Math.Min(60, m.Value.Length)]}"))
            .ToList();
        Assert.True(bad.Count == 0, string.Join(Environment.NewLine, bad));
    }
}
