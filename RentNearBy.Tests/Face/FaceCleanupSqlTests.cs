using System.Text.RegularExpressions;
using RentNearBy.Infrastructure.Services.FacePhotos;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Tests.Face;

// BE-30 / BE-31: statement text of the face clean-up (no database here; the statements run on staging only).
public class FaceCleanupSqlTests
{
    private static string Root() => RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root();

    private static readonly string[] OpenStates = [FaceCheckStates.Queued, FaceCheckStates.Running, FaceCheckStates.AwaitingAdmin];

    [Fact]
    public void The_clear_set_covers_every_column_the_rejected_clean_constraint_names()
    {
        var model = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Infrastructure", "Data", "FaceFeatureModel.cs"));
        var at = model.IndexOf("ck_facechecks_rejected_clean", StringComparison.Ordinal);
        var constraint = model[at..model.IndexOf(");", at, StringComparison.Ordinal)];
        var columns = Regex.Matches(constraint, "\\\\\"(\\w+)\\\\\"").Select(m => m.Groups[1].Value).Where(c => c != "State").Distinct().ToList();
        Assert.Contains("Latitude", columns);
        Assert.Contains("Embedding", columns);
        Assert.Contains("FramePaths", columns);
        foreach (var column in columns) Assert.Contains($"\"{column}\"", FaceCheckSql.ClearSensitiveSet);
    }

    [Fact]
    public void The_clear_set_also_drops_the_other_persons_id_and_the_challenge_result()
    {
        foreach (var column in new[] { "AccuracyM", "MockLocation", "IpCity", "ChallengePassed", "DuplicateFlag", "DuplicateOfUserId", "FramesExpireAt", "DeviceHash", "IntegritySummary" })
            Assert.Contains($"\"{column}\"", FaceCheckSql.ClearSensitiveSet);
        foreach (var kept in new[] { "\"State\"", "\"ReasonCode\"", "\"ModelVersion\"", "\"UserId\"", "\"CreatedAt\"" })
            Assert.DoesNotContain(kept, FaceCheckSql.ClearSensitiveSet);
    }

    [Fact]
    public void Terminal_sweep_never_touches_open_attempts_and_clears_and_queues_in_one_statement()
    {
        var sql = FaceCheckSql.SweepTerminalFramesSql;
        foreach (var open in OpenStates) Assert.DoesNotContain($"'{open}'", sql);
        foreach (var done in new[] { FaceCheckStates.Approved, FaceCheckStates.AdminRejected, FaceCheckStates.Retake, FaceCheckStates.Error, FaceCheckStates.AutoRejected })
            Assert.Contains($"'{done}'", sql);
        Assert.Contains("cardinality(\"FramePaths\") > 0", sql);
        Assert.Contains("FOR UPDATE SKIP LOCKED", sql);
        Assert.Contains("\"FramePaths\" = ARRAY[]::text[]", sql);
        Assert.Contains("INSERT INTO \"CloudinaryDeletions\"", sql);
        Assert.Contains($"'{CloudinaryAccounts.Face}'", sql);
        Assert.Contains($"'{CloudinaryDeliveryTypes.Authenticated}'", sql);
        Assert.Contains("unnest(stale.\"FramePaths\")", sql);
        Assert.Contains("@grace", sql);
    }

    [Fact]
    public void Ending_a_running_check_without_a_pass_is_one_guarded_statement_that_clears_and_queues()
    {
        var sql = FaceCheckSql.FinishRejectedSql;
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(sql, $"\"State\" = '{FaceCheckStates.Running}'").Count);
        Assert.Contains("SET \"State\" = @state, \"ReasonCode\" = @reason", sql);
        Assert.Contains(FaceCheckSql.ClearSensitiveSet, sql);
        Assert.Contains("unnest(cur.\"FramePaths\")", sql);
        Assert.Contains($"'{CloudinaryAccounts.Face}'", sql);
        Assert.Contains("FOR UPDATE", sql);
        Assert.Contains("SELECT count(*)::int AS \"Value\" FROM moved", sql);
    }

    [Fact]
    public async Task Only_AutoRejected_and_Error_may_be_written_through_the_reject_path()
    {
        Assert.True(FaceCheckFinish.IsRejectState(FaceCheckStates.AutoRejected));
        Assert.True(FaceCheckFinish.IsRejectState(FaceCheckStates.Error));
        foreach (var state in new[] { FaceCheckStates.Approved, FaceCheckStates.AwaitingAdmin, FaceCheckStates.Queued, FaceCheckStates.Retake, "x" })
        {
            Assert.False(FaceCheckFinish.IsRejectState(state));
            await Assert.ThrowsAsync<ArgumentException>(() => FaceCheckFinish.RejectAsync(null!, Guid.NewGuid(), state, "NoFace", 1));
        }
        await Assert.ThrowsAsync<ArgumentException>(() => FaceCheckFinish.RejectAsync(null!, Guid.NewGuid(), FaceCheckStates.AutoRejected, "", 1));
        await Assert.ThrowsAsync<ArgumentException>(() => FaceCheckFinish.RejectAsync(null!, Guid.NewGuid(), FaceCheckStates.AutoRejected, new string('x', 21), 1));
    }

    [Fact]
    public void The_main_deletion_queue_refuses_a_face_row()
    {
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Infrastructure", "Services", "Photos", "CloudinaryDeletionQueue.cs"));
        var enqueue = src[src.IndexOf("public async Task<IReadOnlyList<DeletionRow>> EnqueueAsync(", StringComparison.Ordinal)..];
        Assert.True(enqueue.IndexOf("throw new ArgumentException", StringComparison.Ordinal) < enqueue.IndexOf("SqlQueryRaw", StringComparison.Ordinal));
        Assert.Contains("account != CloudinaryAccounts.Main", enqueue);
    }

    [Fact]
    public void Expiry_is_one_guarded_statement_that_clears_queues_and_resets_the_user()
    {
        var sql = FaceCheckSql.ExpireAwaitingSql;
        Assert.Contains($"\"State\" = '{FaceCheckStates.AwaitingAdmin}' AND \"FramesExpireAt\" <= now()", sql);
        Assert.Contains($"f.\"State\" = '{FaceCheckStates.AwaitingAdmin}'", sql);
        Assert.Contains($"SET \"State\" = '{FaceCheckStates.Retake}'", sql);
        Assert.Contains("\"Decision\" = 'Retake'", sql);
        Assert.Contains(FaceCheckSql.ClearSensitiveSet, sql);
        Assert.Contains("FOR UPDATE SKIP LOCKED", sql);
        Assert.Contains("unnest(due.\"FramePaths\")", sql);
        Assert.Contains($"UPDATE \"Users\" u SET \"FaceStatus\" = '{FaceStatuses.None}'", sql);
        Assert.Contains($"u.\"FaceStatus\" = '{FaceStatuses.Review}'", sql);
        Assert.Contains("SELECT \"UserId\", \"Id\" AS \"CheckId\" FROM moved", sql);
    }

    [Fact]
    public void The_decision_the_expiry_writes_is_allowed_by_the_decision_check()
    {
        var model = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Infrastructure", "Data", "FaceFeatureModel.cs"));
        Assert.Contains("'Approved','Rejected','Retake'", model);
        Assert.Contains($"'{FaceCheckStates.Retake}'", FaceCheckSql.ExpireAwaitingSql);
    }

    [Fact]
    public void The_180_day_purge_deletes_only_finished_tiny_rows_and_never_an_approved_or_open_one()
    {
        var sql = FaceCheckSql.PurgeTinyRowsSql;
        foreach (var state in new[] { FaceCheckStates.AutoRejected, FaceCheckStates.Error, FaceCheckStates.AdminRejected, FaceCheckStates.Retake })
            Assert.Contains($"'{state}'", sql);
        foreach (var kept in OpenStates.Append(FaceCheckStates.Approved)) Assert.DoesNotContain($"'{kept}'", sql);
        Assert.Contains("\"CreatedAt\" < @cutoff", sql);
        Assert.Contains("cardinality(\"FramePaths\") = 0", sql);
        Assert.Contains("FOR UPDATE SKIP LOCKED", sql);
        Assert.DoesNotContain("FaceVerifications", sql);
    }

    [Fact]
    public void Account_deletion_queues_frame_paths_and_the_selfie_in_the_face_account()
    {
        var sql = FaceCheckSql.EnqueueUserFaceAssetsSql;
        Assert.Contains("unnest(\"FramePaths\")", sql);
        Assert.Contains("FROM \"FaceChecks\" WHERE \"UserId\" = @user", sql);
        Assert.Contains("\"SelfiePath\" FROM \"FaceVerifications\" WHERE \"UserId\" = @user AND \"SelfiePath\" IS NOT NULL", sql);
        Assert.Contains($"'{CloudinaryAccounts.Face}'", sql);
        Assert.Contains($"'{CloudinaryDeliveryTypes.Authenticated}'", sql);
        Assert.DoesNotContain($"'{CloudinaryAccounts.Main}'", sql);
        Assert.Contains("RETURNING \"Id\", \"Path\"", sql);
    }

    [Fact]
    public void Every_face_insert_lists_every_column_with_a_default_and_never_the_identity_id()
    {
        foreach (var sql in new[] { FaceCheckSql.SweepTerminalFramesSql, FaceCheckSql.ExpireAwaitingSql, FaceCheckSql.EnqueueUserFaceAssetsSql, FaceCheckSql.FinishRejectedSql })
        {
            var insert = sql[sql.IndexOf("INSERT INTO", StringComparison.Ordinal)..];
            insert = insert[..insert.IndexOf("SELECT", StringComparison.Ordinal)];
            foreach (var column in new[] { "Path", "DeliveryType", "Account", "Attempts", "NextAttemptAt", "CreatedAt" }) Assert.Contains($"\"{column}\"", insert);
            Assert.DoesNotContain("\"Id\"", insert);
        }
    }

    [Fact]
    public void The_face_claim_takes_only_face_rows_and_the_main_claim_never_does()
    {
        var face = FaceCheckSql.ClaimDeletionsSql;
        Assert.Contains($"\"Account\" = '{CloudinaryAccounts.Face}'", face);
        Assert.Contains($"\"DeliveryType\" = '{CloudinaryDeliveryTypes.Authenticated}'", face);
        Assert.Contains("FOR UPDATE SKIP LOCKED", face);
        Assert.Contains("\"Attempts\" < @maxAttempts", face);
        Assert.Contains("\"NextAttemptAt\" = now() + (@lease * interval '1 second')", face);
        Assert.DoesNotContain(CloudinaryAccounts.Main, face);
        Assert.DoesNotContain(CloudinaryAccounts.Face, CloudinaryDeletionSweeperService.ClaimSql);
        Assert.DoesNotContain(CloudinaryAccounts.Face, CloudinaryDeletionSweeperService.CloseExpiredSql);
        Assert.Contains($"\"Account\" = '{CloudinaryAccounts.Face}'", FaceCheckSql.CloseExpiredDeletionsSql);
        Assert.Contains("RETURNING \"Id\" AS \"Value\"", FaceCheckSql.CloseExpiredDeletionsSql);
    }

    [Fact]
    public void A_face_row_can_never_reach_the_main_photo_service()
    {
        foreach (var file in new[] { "FaceDeletionQueue.cs", "FaceCleanupService.cs", "FaceDeletionParticipant.cs", "FacePhotoStore.cs" })
        {
            var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Infrastructure", "Services", "FacePhotos", file));
            Assert.DoesNotContain("IPhotoService", src);
            Assert.DoesNotContain("DeletePhotoAsync", src);
            Assert.DoesNotContain("DeleteAllUserPhotosAsync", src);
        }
    }

    [Fact]
    public void Queue_and_sweeper_log_row_ids_and_never_a_path()
    {
        Assert.DoesNotContain("Path", FaceDeletionQueue.FailLog);
        Assert.DoesNotContain(CloudinaryAccounts.Main, FaceCheckSql.ClaimDeletionsSql);
    }
}
