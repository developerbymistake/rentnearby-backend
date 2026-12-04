using System.Text.Json;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.Perf;

// New job push to travellers: the claim and the push pages commit together; the pipeline does the sending.
public class StayJobSeekerPushBatchTests
{
    private static readonly Guid JobId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static string Worker() => File.ReadAllText(Path.Combine(
        CompletionCounterGuardTests.Root(), "RentNearBy.Infrastructure", "Services", "StayJobPostedSeekerWorkerService.cs"));

    [Fact]
    public void Words_and_destination_are_unchanged()
    {
        Assert.Equal(("New job near stays", "Cook at Pine Stay, Nainital"), StayJobPostedSeekerWorkerService.Text("Cook", "Pine Stay", "Nainital"));
        Assert.Equal(("New job near stays", "Cook at a stay"), StayJobPostedSeekerWorkerService.Text("Cook", null, " "));
        var destination = StayJobPostedSeekerWorkerService.Destination(JobId);
        Assert.Equal(UserNotificationRoutes.JobDetail, destination.ActionRoute);
        Assert.Equal(JsonSerializer.Serialize(new { id = JobId }), destination.ActionArgumentsJson);
        Assert.Equal("stay_job_posted", NotificationTypes.ToWireValue(NotificationTypes.StayJobPosted));
    }

    // Shape only: not run against PostgreSQL.
    [Fact]
    public void The_pages_are_one_statement_over_active_seekers_with_a_token()
    {
        var sql = PushFanOut.NewJobSql;
        Assert.Contains("d.\"IsValid\" AND u.\"RoleId\" = @role AND u.\"IsActive\"", sql);
        Assert.Contains("INSERT INTO \"OutboxMessages\"", sql);
        Assert.DoesNotContain("NotificationEvents", sql);
        Assert.Contains("GROUP BY p.page", sql);
        Assert.Equal(500, OutboxTargets.FanOutPageSize);
        Assert.True((PushFanOut.NewJobKeyPrefix(JobId) + "99999").Length <= 120);
    }

    [Fact]
    public void Claim_and_pages_are_one_transaction_with_no_send_in_the_worker()
    {
        var src = Worker();
        int At(string s) => src.IndexOf(s, StringComparison.Ordinal);
        Assert.True(At("BeginTransactionAsync") > 0);
        Assert.True(At("BeginTransactionAsync") < At("SetProperty(j => j.SeekerPushedAt"));
        Assert.True(At("SetProperty(j => j.SeekerPushedAt") < At("PushFanOut.StageNewJobAsync"));
        Assert.True(At("PushFanOut.StageNewJobAsync") < src.LastIndexOf("tx.CommitAsync", StringComparison.Ordinal));
        Assert.DoesNotContain("IFcmService", src);
        Assert.DoesNotContain("SendEachAsync", src);
    }

    [Fact]
    public void A_database_error_requeues_after_a_pause()
    {
        var src = Worker();
        Assert.Contains("await Task.Delay(pause, stoppingToken);", src);
        Assert.Contains("requeue: true", src);
        Assert.Equal(5000, StayJobPostedSeekerWorkerService.RequeueDelayMs);
        Assert.Equal(5000, new SeekerPushRetry().Failed(JobId, new TimeoutException()));
        // The queue keeps null arguments: the shared publisher redeclares it that way.
        Assert.Contains("arguments: null", src);
    }

    [Fact]
    public void A_job_that_always_fails_is_given_up_with_a_growing_pause()
    {
        var retry = new SeekerPushRetry();
        var pauses = new List<int>();
        while (retry.Failed(JobId, new InvalidOperationException("bad row")) is { } pause) pauses.Add(pause);
        Assert.Equal(new[] { 5000, 10000, 20000, 40000, 60000, 60000, 60000 }, pauses);
        // The count starts again after a give up or a success.
        Assert.Equal(5000, retry.Failed(JobId, new InvalidOperationException()));
        retry.Forget(JobId);
        Assert.Equal(5000, retry.Failed(JobId, new InvalidOperationException()));
        Assert.Contains("LogCritical", Worker());
    }

    [Fact]
    public void A_database_outage_is_retried_far_longer()
    {
        var outage = new InvalidOperationException("likely transient", new Npgsql.NpgsqlException("down", new IOException()));
        Assert.True(SeekerPushRetry.IsTransient(outage));
        Assert.False(SeekerPushRetry.IsTransient(new InvalidOperationException("bad row")));
        var retry = new SeekerPushRetry();
        var requeues = 0;
        while (retry.Failed(JobId, outage) != null) requeues++;
        Assert.Equal(SeekerPushRetry.MaxTransientAttempts - 1, requeues);
    }
}
