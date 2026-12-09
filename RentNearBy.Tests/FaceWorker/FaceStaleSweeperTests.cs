using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceWorker;

namespace RentNearBy.Tests.FaceWorker;

// BE-16: a killed worker loses nothing (re-queue once, then Error), whatever the kill switch says.
public class FaceStaleSweeperTests
{
    private readonly FakeWorkStore _store = new();
    private readonly FakeSettler _settler = new();
    private readonly FaceWorkerMetrics _metrics = new();

    private FaceStaleSweeper Sweeper() => new(_store, _settler, WorkerTestKit.Options(o => o.StaleRunningSeconds = 5), _metrics, NullLogger<FaceStaleSweeper>.Instance);

    private FakeWorkStore.Row Stale(int attempt)
    {
        var row = _store.Add(FaceCheckStates.Running, attempt);
        row.StartedAt = DateTime.UtcNow.AddSeconds(-60);
        return row;
    }

    [Fact]
    public async Task A_stale_row_on_its_first_run_goes_back_to_the_queue_and_nothing_is_settled()
    {
        var row = Stale(attempt: 1);
        await Sweeper().SweepOnceAsync(CancellationToken.None);
        Assert.Equal(FaceCheckStates.Queued, row.State);
        Assert.Empty(_settler.Settled);
        Assert.Equal(1, _metrics.StaleRequeued);
    }

    [Fact]
    public async Task A_stale_row_on_its_last_run_ends_in_Error_and_is_settled()
    {
        var row = Stale(attempt: 2);
        await Sweeper().SweepOnceAsync(CancellationToken.None);
        Assert.Equal(FaceCheckStates.Error, row.State);
        Assert.Equal(FaceReasonCodes.Error, row.Reason);
        Assert.Equal([(row.Id, FaceCheckStates.Error)], _settler.Settled);
        Assert.Equal(1, _metrics.DeadLettered);
    }

    [Fact]
    public async Task A_fresh_Running_row_and_a_row_that_moved_meanwhile_are_left_alone()
    {
        var fresh = _store.Add(FaceCheckStates.Running, 2);
        fresh.StartedAt = DateTime.UtcNow;
        var moved = Stale(attempt: 2);
        _store.FinishMoves = false;
        await Sweeper().SweepOnceAsync(CancellationToken.None);
        Assert.Equal(FaceCheckStates.Running, fresh.State);
        Assert.Equal(FaceCheckStates.Running, moved.State);
        Assert.Empty(_settler.Settled);
        Assert.Equal(0, _metrics.DeadLettered);
    }

    [Fact]
    public async Task A_Queued_row_nobody_claimed_in_time_ends_in_Error_and_is_settled_but_a_young_one_is_left()
    {
        var old = _store.Add();
        old.CreatedAt = DateTime.UtcNow.AddSeconds(-700);
        var young = _store.Add();
        await Sweeper().SweepOnceAsync(CancellationToken.None);
        Assert.Equal(FaceCheckStates.Error, old.State);
        Assert.Equal(FaceReasonCodes.Error, old.Reason);
        Assert.Equal(FaceCheckStates.Queued, young.State);
        Assert.Equal([(old.Id, FaceCheckStates.Error)], _settler.Settled);
        Assert.Equal(1, _metrics.DeadLettered);
    }

    [Fact]
    public async Task A_row_that_already_ran_and_was_put_back_keeps_its_tries_even_when_it_is_old()
    {
        var requeued = _store.Add(FaceCheckStates.Queued, attempt: 1);
        requeued.CreatedAt = DateTime.UtcNow.AddSeconds(-700);
        var crashed = Stale(attempt: 1);
        crashed.CreatedAt = DateTime.UtcNow.AddSeconds(-700);
        await Sweeper().SweepOnceAsync(CancellationToken.None);
        Assert.Equal(FaceCheckStates.Queued, requeued.State);
        Assert.Equal(FaceCheckStates.Queued, crashed.State);
        Assert.Empty(_settler.Settled);
    }

    [Fact]
    public async Task A_late_run_of_an_earlier_claim_cannot_settle_the_row_a_second_claim_owns()
    {
        var row = _store.Add(FaceCheckStates.Running, attempt: 2);
        Assert.False(await _store.FinishRejectedAsync(row.Id, 1, row.UserId, FaceCheckStates.Error, FaceReasonCodes.ModelFailed, null, CancellationToken.None));
        Assert.False(await _store.RequeueAsync(row.Id, 1, 2, refund: false, 30, CancellationToken.None));
        Assert.Equal(FaceCheckStates.Running, row.State);
    }

    [Fact]
    public async Task A_database_error_is_logged_not_thrown()
    {
        Stale(attempt: 2);
        _store.FinishThrows = true;
        await Sweeper().SweepOnceAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_stats_line_reads_the_queue_and_never_throws()
    {
        _store.Add();
        var stats = new FaceWorkerStatsService(_store, WorkerTestKit.Options(), Microsoft.Extensions.Options.Options.Create(new FaceOptions()), _metrics, NullLogger<FaceWorkerStatsService>.Instance);
        await stats.LogOnceAsync(CancellationToken.None);
    }
}
