using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceWorker;

namespace RentNearBy.Tests.FaceWorker;

// BE-16: the state machine around the stage runner (logic only; the statements are pinned in FaceWorkerSqlTests).
public class FaceCheckProcessorTests
{
    private readonly FakeWorkStore _store = new();
    private readonly FakeSessions _sessions = new();
    private readonly FakeSettler _settler = new();
    private readonly FaceWorkerMetrics _metrics = new();

    private async Task<(FakeWorkStore.Row Row, FakeRunner Runner)> RunAsync(Func<FaceWorkItem, CancellationToken, Task<FaceStageOutcome>> run, int attempt = 0,
        CancellationToken stop = default, Action<FaceWorkerOptions>? tweak = null)
    {
        var row = _store.Add(attempt: attempt);
        var runner = new FakeRunner(run);
        var processor = WorkerTestKit.Processor(_store, _sessions, _settler, runner, _metrics, tweak);
        var item = await _store.ClaimAsync(CancellationToken.None);
        await processor.ProcessAsync(item!, stop);
        return (row, runner);
    }

    [Fact]
    public async Task A_pass_moves_to_AwaitingAdmin_and_settles_once()
    {
        var (row, runner) = await RunAsync((_, _) => Task.FromResult(FakeRunner.Pass("a", "b")));
        Assert.Equal(FaceCheckStates.AwaitingAdmin, row.State);
        Assert.Equal(new[] { "pass:" + new FaceWorkerOptions().ReviewDays * 86400 }, _store.Calls);
        Assert.Equal([(row.Id, FaceCheckStates.AwaitingAdmin)], _settler.Settled);
        Assert.Equal(1, _metrics.Passed);
        Assert.Equal("{\"t\":1}", runner.Seen.Single().PayloadJson);
        Assert.Equal(1, runner.Seen.Single().Attempt);
    }

    [Fact]
    public async Task A_verdict_reject_ends_AutoRejected_with_its_reason_and_settles()
    {
        var (row, _) = await RunAsync((_, _) => Task.FromResult(FakeRunner.Reject(FaceReasonCodes.SpoofSuspected)));
        Assert.Equal(FaceCheckStates.AutoRejected, row.State);
        Assert.Equal(FaceReasonCodes.SpoofSuspected, row.Reason);
        Assert.Equal([(row.Id, FaceCheckStates.AutoRejected)], _settler.Settled);
        Assert.Equal([FaceReasonCodes.SpoofSuspected], _settler.Reasons);
        Assert.Equal(1, _metrics.Rejected);
        Assert.Equal(0, _metrics.DeadLettered);
    }

    [Fact]
    public async Task An_Error_outcome_is_a_dead_letter_and_not_a_rejection()
    {
        var (row, _) = await RunAsync((_, _) => Task.FromResult(FakeRunner.Reject(FaceReasonCodes.FramesGone, FaceCheckStates.Error)));
        Assert.Equal(FaceCheckStates.Error, row.State);
        Assert.Equal(1, _metrics.DeadLettered);
        Assert.Equal(0, _metrics.Rejected);
    }

    [Fact]
    public async Task A_lost_guard_writes_nothing_after_it()
    {
        _store.PassMoves = false;
        var (row, _) = await RunAsync((_, _) => Task.FromResult(FakeRunner.Pass()));
        Assert.Equal(FaceCheckStates.Running, row.State);
        Assert.Empty(_settler.Settled);
        Assert.Equal(1, _metrics.Lost);
        Assert.Equal(0, _metrics.Passed);

        _store.FinishMoves = false;
        await RunAsync((_, _) => Task.FromResult(FakeRunner.Reject()));
        Assert.Empty(_settler.Settled);
        Assert.Equal(2, _metrics.Lost);
    }

    [Fact]
    public async Task A_model_exception_requeues_once_then_ends_in_Error_without_a_try()
    {
        var calls = 0;
        var row = _store.Add();
        var runner = new FakeRunner((_, _) => { calls++; throw new InvalidOperationException("boom"); });
        var processor = WorkerTestKit.Processor(_store, _sessions, _settler, runner, _metrics, o => o.RetryDelaySeconds = 0);

        await processor.ProcessAsync((await _store.ClaimAsync(CancellationToken.None))!, CancellationToken.None);
        Assert.Equal(FaceCheckStates.Queued, row.State);
        Assert.Equal(1, row.Attempt);
        Assert.Empty(_settler.Settled);
        Assert.Equal(1, _metrics.Retried);

        await processor.ProcessAsync((await _store.ClaimAsync(CancellationToken.None))!, CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Equal(FaceCheckStates.Error, row.State);
        Assert.Equal(FaceReasonCodes.ModelFailed, row.Reason);
        Assert.Equal([(row.Id, FaceCheckStates.Error)], _settler.Settled);
        Assert.Equal(1, _metrics.DeadLettered);
    }

    [Fact]
    public async Task A_timeout_counts_as_a_failure_but_a_shutdown_does_not()
    {
        var (timedOut, _) = await RunAsync(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return FakeRunner.Pass(); });
        Assert.Equal(FaceCheckStates.Queued, timedOut.State);
        Assert.Equal(1, timedOut.Attempt);
        Assert.Equal(1, _metrics.Retried);

        using var stop = new CancellationTokenSource();
        var (stopped, _) = await RunAsync(async (_, ct) => { stop.Cancel(); await Task.Delay(Timeout.Infinite, ct); return FakeRunner.Pass(); }, stop: stop.Token);
        Assert.Equal(FaceCheckStates.Queued, stopped.State);
        Assert.Equal(0, stopped.Attempt);
        Assert.Contains("requeue:refund", _store.Calls);
        Assert.Equal(1, _metrics.Retried);
        Assert.Equal(1, _metrics.Deferred);
        Assert.Empty(_settler.Settled);
    }

    [Fact]
    public async Task Redis_down_gives_the_claim_back_and_never_reaches_the_runner()
    {
        _sessions.PayloadThrows = true;
        var (row, runner) = await RunAsync((_, _) => Task.FromResult(FakeRunner.Pass()));
        Assert.Empty(runner.Seen);
        Assert.Equal(FaceCheckStates.Queued, row.State);
        Assert.Equal(0, row.Attempt);
        Assert.Equal(1, _metrics.Deferred);
        Assert.Empty(_settler.Settled);
    }

    [Theory]
    [InlineData("Approved", "NoMatch")]
    [InlineData("AutoRejected", "")]
    [InlineData("AutoRejected", "ThisReasonCodeIsFarTooLongForTheColumn")]
    public async Task An_outcome_the_state_machine_does_not_allow_is_a_failure_not_a_write(string state, string reason)
    {
        var (row, _) = await RunAsync((_, _) => Task.FromResult<FaceStageOutcome>(new FaceStageOutcome.Rejected(state, reason)));
        Assert.Equal(FaceCheckStates.Queued, row.State);
        Assert.DoesNotContain(_store.Calls, c => c.StartsWith("finish", StringComparison.Ordinal));
        Assert.Equal(1, _metrics.Retried);
    }

    [Fact]
    public async Task A_pass_cannot_keep_a_frame_the_row_does_not_hold()
    {
        var (row, _) = await RunAsync((_, _) => Task.FromResult(FakeRunner.Pass("a", "not-mine")));
        Assert.Equal(FaceCheckStates.Queued, row.State);
        Assert.DoesNotContain(_store.Calls, c => c.StartsWith("pass", StringComparison.Ordinal));
    }

    private static void Fast(FaceWorkerOptions o) { o.WriteRetryMilliseconds = 1; o.RetryDelaySeconds = 0; }

    [Fact]
    public async Task A_store_failure_that_lasts_hands_the_row_back_for_a_delayed_retry_and_settles_nothing()
    {
        _store.FinishThrows = true;
        var (row, _) = await RunAsync((_, _) => Task.FromResult(FakeRunner.Reject()), tweak: Fast);
        Assert.Equal(FaceCheckStates.Queued, row.State);
        Assert.Empty(_settler.Settled);
        Assert.Equal(1, _metrics.ProcessFailed);
    }

    [Fact]
    public async Task When_even_the_hand_back_fails_the_row_is_left_Running_for_the_sweeper()
    {
        _store.FinishThrows = true;
        _store.RequeueThrows = true;
        var (row, _) = await RunAsync((_, _) => Task.FromResult(FakeRunner.Reject()), tweak: Fast);
        Assert.Equal(FaceCheckStates.Running, row.State);
        Assert.Empty(_settler.Settled);
    }

    [Fact]
    public async Task One_database_blip_on_a_result_write_is_retried_in_place()
    {
        _store.PassThrowsTimes = 1;
        var (row, _) = await RunAsync((_, _) => Task.FromResult(FakeRunner.Pass()), tweak: Fast);
        Assert.Equal(FaceCheckStates.AwaitingAdmin, row.State);
        Assert.Equal([(row.Id, FaceCheckStates.AwaitingAdmin)], _settler.Settled);
        Assert.Equal(0, _metrics.ProcessFailed);

        _store.FinishThrowsTimes = 1;
        var (rejected, _) = await RunAsync((_, _) => Task.FromResult(FakeRunner.Reject()), tweak: Fast);
        Assert.Equal(FaceCheckStates.AutoRejected, rejected.State);
    }

    [Fact]
    public async Task A_failed_run_waits_before_it_can_be_claimed_again_and_a_given_back_claim_does_not()
    {
        var row = _store.Add();
        var runner = new FakeRunner((_, _) => throw new InvalidOperationException("boom"));
        var processor = WorkerTestKit.Processor(_store, _sessions, _settler, runner, _metrics, o => o.RetryDelaySeconds = 30);
        await processor.ProcessAsync((await _store.ClaimAsync(CancellationToken.None))!, CancellationToken.None);
        Assert.Equal(30, _store.RequeueDelay);
        Assert.Equal(FaceCheckStates.Queued, row.State);
        Assert.Null(await _store.ClaimAsync(CancellationToken.None));
        row.NotBefore = DateTime.UtcNow.AddSeconds(-1);
        Assert.NotNull(await _store.ClaimAsync(CancellationToken.None));
    }

    [Fact]
    public async Task An_integrity_outage_that_outlasts_the_runs_ends_as_IntegrityDown()
    {
        var row = _store.Add();
        var runner = new FakeRunner((_, _) => throw new RentNearBy.Infrastructure.Services.FaceStages.FaceStageUnavailableException("integrity"));
        var processor = WorkerTestKit.Processor(_store, _sessions, _settler, runner, _metrics, Fast);
        await processor.ProcessAsync((await _store.ClaimAsync(CancellationToken.None))!, CancellationToken.None);
        await processor.ProcessAsync((await _store.ClaimAsync(CancellationToken.None))!, CancellationToken.None);
        Assert.Equal(FaceCheckStates.Error, row.State);
        Assert.Equal(FaceReasonCodes.IntegrityDown, row.Reason);
    }

    [Fact]
    public async Task A_pass_without_a_kept_frame_or_with_a_bad_number_or_an_over_long_value_is_a_failure_not_a_write()
    {
        FaceStageOutcome Pass(string[] keep, float match = 0.8f, string model = "m1", string integrity = "ok")
            => new FaceStageOutcome.Passed(new FacePassData(match, 0.9f, true, integrity, false, null, new byte[512], keep, model));
        FaceStageOutcome[] bad =
        [
            Pass([]), Pass(["a"], float.NaN), Pass(["a"], float.PositiveInfinity), Pass(["a"], model: new string('m', 97)), Pass(["a"], integrity: new string('i', 81)),
            new FaceStageOutcome.Rejected(FaceCheckStates.AutoRejected, FaceReasonCodes.NoMatch, new string('m', 97)),
        ];
        foreach (var outcome in bad)
        {
            var (row, _) = await RunAsync((_, _) => Task.FromResult(outcome), tweak: o => o.WriteRetryMilliseconds = 1);
            Assert.Equal(FaceCheckStates.Queued, row.State);
        }
        Assert.DoesNotContain(_store.Calls, c => c.StartsWith("pass", StringComparison.Ordinal) || c.StartsWith("finish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_total_and_stage_timings_reach_the_metrics()
    {
        await RunAsync((item, _) => Task.FromResult(FakeRunner.Pass()));
        Assert.Contains(FaceWorkerMetrics.TotalStage, _metrics.Stages);
        var clock = new FaceStageClock(_metrics.RecordStage);
        using (clock.Stage("yunet")) Thread.Sleep(5);
        Assert.True(_metrics.Percentiles("yunet").P50 >= 4);
    }
}
