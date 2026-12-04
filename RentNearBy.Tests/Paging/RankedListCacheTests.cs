using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Paging;

namespace RentNearBy.Tests.Paging;

public class RankedListCacheTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Scoped;

    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);

    private static RankedListCache Cache(Clock? clock = null)
    {
        var services = new ServiceCollection().AddScoped<Scoped>().BuildServiceProvider(validateScopes: true);
        return new RankedListCache(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RankedListCache>.Instance, clock);
    }

    private static Func<IServiceProvider, CancellationToken, Task<List<int>>> Load(Action count, Task? gate = null)
        => async (sp, _) =>
        {
            Assert.NotNull(sp.GetRequiredService<Scoped>());
            count();
            if (gate is not null) await gate;
            return [1, 2, 3];
        };

    [Fact]
    public async Task AYoungEntryIsReturned_AnOlderOneIsRebuilt()
    {
        var clock = new Clock();
        using var cache = Cache(clock);
        var builds = 0;
        var maxAge = TimeSpan.FromSeconds(10);

        await cache.GetAsync("k", Ttl, maxAge, Load(() => builds++));
        clock.Now += TimeSpan.FromSeconds(9);
        await cache.GetAsync("k", Ttl, maxAge, Load(() => builds++));
        Assert.Equal(1, builds);

        clock.Now += TimeSpan.FromSeconds(2);
        // A later page accepts the whole ttl; a first page does not.
        await cache.GetAsync("k", Ttl, Ttl, Load(() => builds++));
        Assert.Equal(1, builds);
        await cache.GetAsync("k", Ttl, maxAge, Load(() => builds++));
        Assert.Equal(2, builds);
    }

    [Fact]
    public async Task OneBuildPerKeyForConcurrentCallers_NotCancelledByTheOneThatLeaves()
    {
        using var cache = Cache();
        var builds = 0;
        var gate = new TaskCompletionSource();
        using var leaving = new CancellationTokenSource();

        var first = cache.GetAsync("k", Ttl, Ttl, Load(() => Interlocked.Increment(ref builds), gate.Task), leaving.Token);
        var second = cache.GetAsync("k", Ttl, Ttl, Load(() => Interlocked.Increment(ref builds), gate.Task));
        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        gate.SetResult();

        Assert.Equal(3, (await second).Count);
        Assert.Equal(1, builds);
    }

    [Fact]
    public async Task AFailedBuildIsNotKept()
    {
        using var cache = Cache();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetAsync<int>("k", Ttl, Ttl, (_, _) => throw new InvalidOperationException()));
        Assert.Equal(3, (await cache.GetAsync("k", Ttl, Ttl, Load(() => { }))).Count);
    }

    private static async Task<(Task<IReadOnlyList<int>>[] Running, TaskCompletionSource Gate)> FillSlots(
        RankedListCache cache, RankedBuild build, int slots)
    {
        var gate = new TaskCompletionSource();
        var started = 0;
        var running = Enumerable.Range(0, slots)
            .Select(i => cache.GetAsync($"{build}{i}", Ttl, Ttl, Load(() => Interlocked.Increment(ref started), gate.Task), build: build))
            .ToArray();
        while (Volatile.Read(ref started) < slots) await Task.Delay(10, TestContext.Current.CancellationToken);
        return (running, gate);
    }

    [Theory]
    [InlineData(RankedBuild.District, RankedListCache.DistrictBuilds)]
    [InlineData(RankedBuild.Going, RankedListCache.GoingBuilds)]
    public async Task EveryBuildSlotTaken_IsBusy(RankedBuild build, int slots)
    {
        using var cache = Cache();
        var (running, gate) = await FillSlots(cache, build, slots);

        await Assert.ThrowsAsync<FeedBusyException>(() => cache.GetAsync("late", Ttl, Ttl, Load(() => { }), build: build));
        gate.SetResult();
        await Task.WhenAll(running);
    }

    [Fact]
    public async Task StuckGoingBuilds_NeverStopADistrictBuild()
    {
        using var cache = Cache();
        var (running, gate) = await FillSlots(cache, RankedBuild.Going, RankedListCache.GoingBuilds);

        Assert.Equal(3, (await cache.GetAsync("district", Ttl, Ttl, Load(() => { }))).Count);
        gate.SetResult();
        await Task.WhenAll(running);
    }

    [Fact]
    public async Task APeekNeverBuilds()
    {
        var clock = new Clock();
        using var cache = Cache(clock);
        Assert.False(cache.TryPeek<int>("k", Ttl, out _));
        await cache.GetAsync("k", Ttl, Ttl, Load(() => { }));
        Assert.True(cache.TryPeek<int>("k", Ttl, out var rows));
        Assert.Equal(3, rows.Count);
        clock.Now += Ttl + TimeSpan.FromSeconds(1);
        Assert.False(cache.TryPeek<int>("k", Ttl, out _));
    }
}
