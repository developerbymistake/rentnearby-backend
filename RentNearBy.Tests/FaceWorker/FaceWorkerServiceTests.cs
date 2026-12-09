using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceWorker;

namespace RentNearBy.Tests.FaceWorker;

// BE-16: the claim loop. Slots are taken before a row is claimed; a closed kill switch or a missing runner claims nothing.
public class FaceWorkerServiceTests
{
    private sealed class GateProcessor : IFaceCheckProcessor
    {
        public readonly SemaphoreSlim Release = new(0);
        public int Started;
        public int Running;
        public int MaxRunning;
        public int Done;

        public async Task ProcessAsync(FaceWorkItem claimed, CancellationToken stop)
        {
            Interlocked.Increment(ref Started);
            var now = Interlocked.Increment(ref Running);
            int max;
            while (now > (max = Volatile.Read(ref MaxRunning)) && Interlocked.CompareExchange(ref MaxRunning, now, max) != max) { }
            await Release.WaitAsync();
            Interlocked.Decrement(ref Running);
            Interlocked.Increment(ref Done);
        }
    }

    private static FaceWorkerService Service(FakeWorkStore store, FakeFlags flags, GateProcessor processor, bool runner = true, int workers = 2, bool enabled = true,
        Action<FaceWorkerOptions>? tweak = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IFaceCheckProcessor>(processor);
        if (runner) services.AddSingleton<IFaceStageRunner>(new FakeRunner((_, _) => Task.FromResult(FakeRunner.Pass())));
        var face = Microsoft.Extensions.Options.Options.Create(new FaceOptions { Enabled = enabled, WorkerCount = workers });
        return new FaceWorkerService(store, flags, services.BuildServiceProvider(), face, WorkerTestKit.Options(tweak), new FaceWorkerMetrics(), NullLogger<FaceWorkerService>.Instance);
    }

    [Fact]
    public async Task A_closed_switch_or_a_missing_runner_claims_nothing()
    {
        var store = new FakeWorkStore();
        store.Add();
        using var slots = new SemaphoreSlim(2);
        Assert.Equal(FaceWorkerService.Step.Paused, await Service(store, new FakeFlags(false), new GateProcessor()).StepAsync(slots, CancellationToken.None));
        Assert.Equal(FaceWorkerService.Step.Paused, await Service(store, new FakeFlags(), new GateProcessor(), enabled: false).StepAsync(slots, CancellationToken.None));
        Assert.Equal(FaceWorkerService.Step.Paused, await Service(store, new FakeFlags(), new GateProcessor(), runner: false).StepAsync(slots, CancellationToken.None));
        Assert.Equal(0, store.Claims);
        Assert.Equal(2, slots.CurrentCount);
    }

    [Fact]
    public async Task An_empty_queue_gives_the_slot_back()
    {
        var store = new FakeWorkStore();
        using var slots = new SemaphoreSlim(2);
        Assert.Equal(FaceWorkerService.Step.Empty, await Service(store, new FakeFlags(), new GateProcessor()).StepAsync(slots, CancellationToken.None));
        Assert.Equal(2, slots.CurrentCount);
    }

    [Fact]
    public async Task A_database_error_gives_the_slot_back_and_asks_for_a_back_off()
    {
        var store = new FakeWorkStore { ClaimThrows = true };
        using var slots = new SemaphoreSlim(2);
        Assert.Equal(FaceWorkerService.Step.DbError, await Service(store, new FakeFlags(), new GateProcessor()).StepAsync(slots, CancellationToken.None));
        Assert.Equal(2, slots.CurrentCount);
    }

    [Fact]
    public async Task No_row_is_claimed_while_every_slot_is_busy()
    {
        var store = new FakeWorkStore();
        for (var i = 0; i < 5; i++) store.Add();
        var processor = new GateProcessor();
        var service = Service(store, new FakeFlags(), processor, workers: 2);
        using var slots = new SemaphoreSlim(2);

        Assert.Equal(FaceWorkerService.Step.Claimed, await service.StepAsync(slots, CancellationToken.None));
        Assert.Equal(FaceWorkerService.Step.Claimed, await service.StepAsync(slots, CancellationToken.None));
        var third = service.StepAsync(slots, CancellationToken.None);
        await Task.Delay(200);
        Assert.False(third.IsCompleted);
        Assert.Equal(2, store.Claims);

        processor.Release.Release();
        Assert.Equal(FaceWorkerService.Step.Claimed, await third.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(3, store.Claims);
        processor.Release.Release(10);
    }

    [Fact]
    public async Task The_loop_drains_the_queue_within_the_concurrency_cap_and_stops_cleanly()
    {
        var store = new FakeWorkStore();
        for (var i = 0; i < 6; i++) store.Add();
        var processor = new GateProcessor();
        processor.Release.Release(100);
        var service = Service(store, new FakeFlags(), processor, workers: 2);

        await service.StartAsync(CancellationToken.None);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref processor.Done) < 6 && DateTime.UtcNow < until) await Task.Delay(20);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(6, processor.Done);
        Assert.InRange(processor.MaxRunning, 1, 2);
    }

    [Fact]
    public async Task Stopping_hands_the_stop_token_to_the_running_checks_and_waits_for_them_within_the_grace()
    {
        var store = new FakeWorkStore();
        store.Add();
        CancellationToken seen = default;
        var started = new TaskCompletionSource();
        var processor = new StopAwareProcessor(started, t => seen = t);
        var services = new ServiceCollection();
        services.AddSingleton<IFaceCheckProcessor>(processor);
        services.AddSingleton<IFaceStageRunner>(new FakeRunner((_, _) => Task.FromResult(FakeRunner.Pass())));
        var service = new FaceWorkerService(store, new FakeFlags(), services.BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(new FaceOptions { Enabled = true, WorkerCount = 1 }), WorkerTestKit.Options(), new FaceWorkerMetrics(), NullLogger<FaceWorkerService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.True(seen.IsCancellationRequested);
        Assert.True(processor.Finished);
    }

    private sealed class StopAwareProcessor(TaskCompletionSource started, Action<CancellationToken> see) : IFaceCheckProcessor
    {
        public bool Finished;

        public async Task ProcessAsync(FaceWorkItem claimed, CancellationToken stop)
        {
            see(stop);
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, stop); } catch (OperationCanceledException) { }
            Finished = true;
        }
    }
}
