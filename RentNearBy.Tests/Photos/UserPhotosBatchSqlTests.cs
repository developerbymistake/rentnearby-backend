using System.Text.RegularExpressions;
using RentNearBy.Core.Entities;
using RentNearBy.Infrastructure.Services.Photos;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.Photos;

// SQL text and wiring only (no database runs here): statement shape, order of the steps, the one shared rewrite path.
public class UserPhotosBatchSqlTests
{
    private static string Root => CompletionCounterGuardTests.Root();
    private static string Src(params string[] parts) => File.ReadAllText(Path.Combine([Root, .. parts]));

    private static string Slice(string src, string from, string to)
    {
        var start = src.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, from);
        var end = src.IndexOf(to, start + from.Length, StringComparison.Ordinal);
        Assert.True(end > start, to);
        return src[start..end];
    }

    [Fact]
    public void Insert_lists_every_column_of_the_row()
    {
        foreach (var column in new[] { "Id", "UserId", "Position", "PhotoUrl", "FilePath", "CreatedAt", "FaceRecheckDue" })
            Assert.Contains($"\"{column}\"", UserPhotosService.InsertRowsSql);
        Assert.Contains("unnest(@ids, @positions, @urls, @paths, @created, @due)", UserPhotosService.InsertRowsSql);
    }

    [Fact]
    public void The_rewrite_is_delete_then_insert_as_two_statements_never_one_cte()
    {
        Assert.DoesNotContain("WITH", UserPhotosService.DeleteRowsSql);
        Assert.DoesNotContain("WITH", UserPhotosService.InsertRowsSql);
        Assert.DoesNotContain("UPDATE", UserPhotosService.InsertRowsSql);
        var apply = Slice(Src("RentNearBy.Infrastructure", "Services", "Photos", "UserPhotosService.cs"), "public async Task<UserPhotosApply> ApplyAsync(", "private static NpgsqlParameter");
        int At(string s) => apply.IndexOf(s, StringComparison.Ordinal);
        Assert.True(At("DeleteRowsSql") < At("InsertRowsSql"));
        Assert.True(At("InsertRowsSql") < At("MirrorSql"));
        Assert.True(At("MirrorSql") < At("EnqueueAsync"));
        Assert.True(At("EnqueueAsync") < At("ResetStatusSql"));
        Assert.True(At("ResetStatusSql") < At("RetakeSql"));
        Assert.DoesNotContain("BeginTransaction", apply);
    }

    [Fact]
    public void The_user_row_is_locked_before_the_rows_are_read()
    {
        Assert.Contains("FOR UPDATE", UserPhotosService.LockUserSql);
        var lockBody = Slice(Src("RentNearBy.Infrastructure", "Services", "Photos", "UserPhotosService.cs"), "public async Task<UserPhotoState?> LockAsync(", "public async Task<UserPhotosApply> ApplyBatchAsync(");
        Assert.True(lockBody.IndexOf("LockUserSql", StringComparison.Ordinal) < lockBody.IndexOf("ReadRowsSql", StringComparison.Ordinal));
        Assert.Contains("ORDER BY \"Position\"", UserPhotosService.ReadRowsSql);
    }

    [Fact]
    public void Batch_transaction_locks_resolves_applies_then_commits_with_the_lock_timeout()
    {
        var batch = Slice(Src("RentNearBy.Infrastructure", "Services", "Photos", "UserPhotosService.cs"), "public async Task<UserPhotosApply> ApplyBatchAsync(", "public async Task<UserPhotosApply> ApplyAsync(");
        int At(string s) => batch.IndexOf(s, StringComparison.Ordinal);
        Assert.True(At("BeginTransactionAsync") < At("LockTimeout.SetAsync"));
        Assert.True(At("LockTimeout.SetAsync") < At("LockAsync("));
        Assert.True(At("LockAsync(") < At("UserPhotoPlan.Resolve("));
        Assert.True(At("UserPhotoPlan.Resolve(") < At("ApplyAsync("));
        Assert.True(At("ApplyAsync(") < At("CommitAsync"));
        Assert.Contains("LockTimeout.RunAsync", batch);
        Assert.Contains("PgRetry.OnceAsync", batch);
    }

    [Fact]
    public void Mirror_sets_url_and_path_together_and_stamps_only_when_Main_changed()
    {
        var sql = UserPhotosService.MirrorSql;
        Assert.Contains("\"ProfilePhotoUrl\" = @url, \"ProfilePhotoPath\" = @path", sql);
        Assert.Contains("CASE WHEN \"ProfilePhotoPath\" IS DISTINCT FROM @path THEN now() ELSE \"ProfilePhotoUpdatedAt\" END", sql);
        Assert.Contains("WHERE \"Id\" = @user", sql);
    }

    [Fact]
    public void Reset_clears_status_and_cancels_only_a_live_attempt()
    {
        Assert.Contains("\"FaceStatus\" = 'None', \"FaceVerifiedAt\" = NULL", UserPhotosService.ResetStatusSql);
        Assert.Contains("\"State\" IN ('Queued', 'Running', 'AwaitingAdmin')", UserPhotosService.RetakeSql);
        Assert.Contains("\"State\" = 'Retake'", UserPhotosService.RetakeSql);
        Assert.Contains("\"State\" IN ('Queued', 'Running', 'AwaitingAdmin') FOR UPDATE", UserPhotosService.PendingFramesSql);
    }

    // The Retake row keeps no picture, location, embedding or score (3.5d): every pass-only column of FaceCheck is cleared.
    [Theory]
    [InlineData(nameof(FaceCheck.FramePaths))]
    [InlineData(nameof(FaceCheck.FramesExpireAt))]
    [InlineData(nameof(FaceCheck.MatchScore))]
    [InlineData(nameof(FaceCheck.SpoofScore))]
    [InlineData(nameof(FaceCheck.ChallengePassed))]
    [InlineData(nameof(FaceCheck.DuplicateOfUserId))]
    [InlineData(nameof(FaceCheck.Latitude))]
    [InlineData(nameof(FaceCheck.Longitude))]
    [InlineData(nameof(FaceCheck.AccuracyM))]
    [InlineData(nameof(FaceCheck.MockLocation))]
    [InlineData(nameof(FaceCheck.IpCity))]
    [InlineData(nameof(FaceCheck.Embedding))]
    public void Retake_clears_the_pass_only_column(string column)
        => Assert.Matches($"\"{column}\" = (NULL|ARRAY\\[\\]::text\\[\\])", UserPhotosService.RetakeSql);

    [Fact]
    public void Photo_count_helpers_read_the_user_rows_only()
    {
        Assert.Contains("FROM \"UserPhotos\" WHERE \"UserId\" = @user", UserPhotosService.CountSql);
        Assert.Contains("\"Id\" = ANY(@ids)", UserPhotosService.OwnedCountSql);
        Assert.Contains("ORDER BY \"Position\"", UserPhotosService.ListSql);
    }

    [Fact]
    public void Batch_route_is_seeker_only_limited_and_capped_and_the_single_routes_are_guarded_before_the_limit()
    {
        var routes = Src("RentNearBy.Api", "Endpoints", "UsersEndpoints.cs").Split('\n');
        var put = routes.Single(l => l.Contains("UserPhotoHandlers.PutMyPhotos"));
        Assert.Contains(".SeekerOnly().DisableAntiforgery().UserPhotoLimited().PhotosBatchBodyLimited();", put);
        Assert.Contains(".SeekerOnly();", routes.Single(l => l.Contains("UserPhotoHandlers.GetMyPhotos")));
        var one = routes.Single(l => l.Contains("UserPhotoHandlers.UploadPhoto"));
        Assert.True(one.IndexOf("LegacyPhotoGuarded(SocialErrorTypes.UseBatchPhotos)", StringComparison.Ordinal) < one.IndexOf("UserPhotoLimited()", StringComparison.Ordinal));
        var del = routes.Single(l => l.Contains("UserPhotoHandlers.RemovePhoto"));
        Assert.True(del.IndexOf("LegacyPhotoGuarded(SocialErrorTypes.PhotosMinimum)", StringComparison.Ordinal) < del.IndexOf("UserPhotoLimited()", StringComparison.Ordinal));
    }

    [Fact]
    public void Batch_cap_is_three_photos_plus_overhead_and_the_hourly_limit_is_untouched()
    {
        Assert.Equal(3 * 10 * 1024 * 1024 + 1024 * 1024, RentNearBy.Api.Filters.PhotoBodyLimit.MaxBatchRequestBytes);
        var limits = Src("RentNearBy.Core", "Models", "Owner", "OwnerRateLimitKeys.cs");
        Assert.Matches(@"ProfilePhoto\(Guid userId\)[^;]*\b10\b", limits);
    }

    [Fact]
    public void Put_checks_every_file_and_the_plan_before_the_first_upload_and_cleans_up_on_any_failure()
    {
        var src = Src("RentNearBy.Api", "Handlers", "UserPhotoHandlers.cs");
        var body = src[src.IndexOf("public static async Task<IResult> PutMyPhotos(", StringComparison.Ordinal)..];
        int At(string s) => body.IndexOf(s, StringComparison.Ordinal);
        Assert.True(At("TryGetUserId") < At("UserPhotoPlan.Parse("));
        Assert.True(At("UserPhotoPlan.Parse(") < At("PhotoUpload.Check("));
        Assert.True(At("PhotoUpload.Check(") < At("OwnsAllAsync("));
        Assert.True(At("OwnsAllAsync(") < At("SaveProfilePhotoAsync("));
        Assert.True(At("SaveProfilePhotoAsync(") < At("ApplyBatchAsync("));
        Assert.True(At("ApplyBatchAsync(") < At("RunNowAsync("));
        Assert.Equal(2, Regex.Matches(body, @"deletions\.DiscardAsync\(").Count);
        Assert.Contains("throw;", body);
        Assert.DoesNotContain("DeletePhotoAsync(", body);
        Assert.DoesNotMatch(@"\.Log(Information|Warning|Error|Debug)\(", body);
    }

    [Fact]
    public void Admin_removes_ONE_photo_in_one_transaction_and_keeps_the_single_photo_sql_for_owners()
    {
        var src = Src("RentNearBy.Api", "Handlers", "AdminUserPhotoHandlers.cs");
        var one = Slice(src, "public static async Task<IResult> RemoveProfilePhoto(", "public static NotificationEvent BuildNotice");
        int At(string s) => one.IndexOf(s, StringComparison.Ordinal);
        Assert.DoesNotContain("HasPhotosAsync(", one);
        Assert.True(At("BeginTransactionAsync") < At("LockAsync("));
        Assert.True(At("LockAsync(") < At("state.Rows.Count > 0"));
        Assert.True(At("state.Rows.Count > 0") < At("AfterRemove("));
        Assert.True(At("AfterRemove(") < At("ApplyAsync("));
        Assert.True(At("ApplyAsync(") < At("InboxPush.Stage("));
        Assert.True(At("state.Rows.Count > 0") < At("ClearProfilePhotoSql"));
        Assert.True(At("InboxPush.Stage(") < At("CommitTransactionAsync"));
        Assert.True(At("CommitTransactionAsync") < At("RunNowAsync("));
        Assert.Contains("final.Count < SocialLimits.PhotosMin", one);
        Assert.Contains("\"user.profile_photo.remove\"", one);
    }
}
