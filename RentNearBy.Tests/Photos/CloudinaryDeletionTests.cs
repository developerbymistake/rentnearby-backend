using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Tests.Photos;

// BE-12 sweeper and queue: statement text, back-off and the account rule are pure.
public class CloudinaryDeletionTests
{
    [Fact]
    public void Enqueue_lists_every_column_with_a_default_and_never_the_identity_id()
    {
        var insert = CloudinaryDeletionQueue.EnqueueSql[..CloudinaryDeletionQueue.EnqueueSql.IndexOf("SELECT", StringComparison.Ordinal)];
        foreach (var column in new[] { "Path", "DeliveryType", "Account", "Attempts", "NextAttemptAt", "CreatedAt" })
            Assert.Contains($"\"{column}\"", insert);
        Assert.DoesNotContain("\"Id\"", insert);
        Assert.Contains("RETURNING \"Id\", \"Path\"", CloudinaryDeletionQueue.EnqueueSql);
        Assert.Contains("@delay", CloudinaryDeletionQueue.EnqueueSql);
    }

    [Fact]
    public void Mark_done_only_touches_open_rows()
        => Assert.Contains("\"DoneAt\" IS NULL", CloudinaryDeletionQueue.MarkDoneSql);

    [Fact]
    public void Claim_takes_only_due_open_main_public_rows_with_skip_locked_and_leases_them()
    {
        var sql = CloudinaryDeletionSweeperService.ClaimSql;
        Assert.Contains("\"DoneAt\" IS NULL", sql);
        Assert.Contains("\"NextAttemptAt\" <= now()", sql);
        Assert.Contains($"\"Account\" = '{CloudinaryAccounts.Main}'", sql);
        Assert.Contains($"\"DeliveryType\" = '{CloudinaryDeliveryTypes.Upload}'", sql);
        Assert.Contains("\"Attempts\" < @maxAttempts", sql);
        Assert.Contains("FOR UPDATE SKIP LOCKED", sql);
        Assert.Contains("\"NextAttemptAt\" = now() + (@lease * interval '1 second')", sql);
        Assert.Contains("\"Attempts\" = d.\"Attempts\" + 1", sql);
    }

    [Fact]
    public void A_row_whose_last_lease_expired_without_a_result_is_closed()
    {
        var sql = CloudinaryDeletionSweeperService.CloseExpiredSql;
        Assert.Contains("\"Attempts\" >= @maxAttempts", sql);
        Assert.Contains("\"NextAttemptAt\" <= now()", sql);
        Assert.Contains("\"DoneAt\" IS NULL", sql);
        Assert.Contains("SET \"DoneAt\" = now()", sql);
        Assert.Contains($"\"Account\" = '{CloudinaryAccounts.Main}'", sql);
    }

    [Fact]
    public void Failure_keeps_the_row_open_with_the_error_and_a_later_time()
    {
        Assert.Contains("\"LastError\" = @error", CloudinaryDeletionSweeperService.FailSql);
        Assert.Contains("\"NextAttemptAt\" = now() + (@delay * interval '1 second')", CloudinaryDeletionSweeperService.FailSql);
        Assert.DoesNotContain("DoneAt", CloudinaryDeletionSweeperService.FailSql);
    }

    [Fact]
    public void Giving_up_closes_the_row_with_the_error_so_the_receipt_rule_removes_it()
    {
        Assert.Contains("\"DoneAt\" = now()", CloudinaryDeletionSweeperService.GiveUpSql);
        Assert.Contains("\"LastError\" = @error", CloudinaryDeletionSweeperService.GiveUpSql);
        Assert.Contains("\"DoneAt\" IS NULL", CloudinaryDeletionSweeperService.GiveUpSql);
    }

    [Fact]
    public void Account_deletion_queues_every_user_photo_path_and_the_mirror_before_the_cascade()
    {
        var sql = CloudinaryDeletionQueue.EnqueueUserAssetsSql;
        Assert.Contains("FROM \"UserPhotos\" WHERE \"UserId\" = @user", sql);
        Assert.Contains("\"ProfilePhotoPath\" FROM \"Users\"", sql);
        Assert.Contains("RETURNING \"Id\", \"Path\"", sql);
        foreach (var column in new[] { "Path", "DeliveryType", "Account", "Attempts", "NextAttemptAt", "CreatedAt" })
            Assert.Contains($"\"{column}\"", sql[..sql.IndexOf("SELECT", StringComparison.Ordinal)]);
        var src = File.ReadAllText(Path.Combine(Trips.CompletionCounterGuardTests.Root(), "RentNearBy.Infrastructure", "Services", "AccountDeletionService.cs"));
        var enqueue = src.IndexOf("EnqueueUserAssetsAsync(context, userId)", StringComparison.Ordinal);
        var commit = src.IndexOf("await tx.CommitAsync();", enqueue, StringComparison.Ordinal);
        var delete = src.IndexOf("ExecuteDeleteAsync();", enqueue, StringComparison.Ordinal);
        Assert.True(enqueue > 0 && delete > enqueue && commit > delete);
    }

    [Theory]
    [InlineData(1, 60)]
    [InlineData(2, 120)]
    [InlineData(3, 240)]
    [InlineData(4, 480)]
    [InlineData(9, 15360)]
    [InlineData(10, 21600)]
    [InlineData(50, 21600)]
    [InlineData(0, 60)]
    [InlineData(-3, 60)]
    public void Backoff_doubles_from_one_minute_and_stops_at_six_hours(int attempts, int seconds)
        => Assert.Equal(seconds, CloudinaryDeletionSweeperService.BackoffSeconds(attempts));

    [Fact]
    public void The_first_inline_attempt_comes_before_the_sweeper()
        => Assert.True(CloudinaryDeletionQueue.FirstSweepDelaySeconds > CloudinaryDeletionSweeperService.Tick.TotalSeconds);

    [Fact]
    public void The_lease_outlasts_a_full_batch_of_slow_deletes()
        => Assert.True(CloudinaryDeletionSweeperService.LeaseSeconds >= CloudinaryDeletionSweeperService.BatchSize * 5);

    [Theory]
    [InlineData(null, "error")]
    [InlineData("", "error")]
    [InlineData("boom", "boom")]
    public void Error_text_is_never_empty(string? message, string expected)
        => Assert.Equal(expected, CloudinaryDeletionSweeperService.TrimError(message));

    [Fact]
    public void Error_text_fits_the_column()
        => Assert.Equal(300, CloudinaryDeletionSweeperService.TrimError(new string('x', 900)).Length);

    [Fact]
    public void Http_timeout_counts_as_a_failed_attempt_but_host_shutdown_does_not()
    {
        using var cts = new CancellationTokenSource();
        Assert.True(CloudinaryDeletionSweeperService.IsFailure(new TaskCanceledException(), cts.Token));
        cts.Cancel();
        Assert.False(CloudinaryDeletionSweeperService.IsFailure(new OperationCanceledException(), cts.Token));
    }
}
