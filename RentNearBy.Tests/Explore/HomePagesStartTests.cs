using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Explore;

// The shared first pages of Home are asked for together, without waiting for one another and without the request's context.
public class HomePagesStartTests
{
    private sealed class HeldStore : IFeedPageStore
    {
        public ConcurrentQueue<string> Asked { get; } = new();
        public TaskCompletionSource<string?> Answer { get; } = new();

        public Task<string?> GetAsync(string key)
        {
            Asked.Enqueue(key);
            return Answer.Task;
        }

        public Task SetAsync(string key, string value, TimeSpan ttl, string staleKey, TimeSpan staleTtl) => Task.CompletedTask;

        public Task<bool> TryLockAsync(string lockKey, string token, TimeSpan ttl) => Task.FromResult(true);

        public Task ReleaseAsync(string lockKey, string token) => Task.CompletedTask;
    }

    [Fact]
    public void The_three_home_pages_are_asked_before_any_of_them_answers()
    {
        var store = new HeldStore();
        var metrics = new OutingMetrics();
        var cache = new OutingFeedCache(store, metrics, NullLogger<OutingFeedCache>.Instance);
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var reader = new OutingFeedReader(null!, scopes, cache, null!, null!, null!, metrics, TimeProvider.System, null!, null!);

        reader.StartHomePages(EventScope.All);

        FeedPageSpec[] specs =
        [
            FeedPageSpec.Popular(null), FeedPageSpec.ByStart(null, OutingLimits.UpcomingDays), FeedPageSpec.LatestEvents(EventScope.All),
        ];
        Assert.Equal(specs.Select(s => s.Key(FeedKinds.WireAll, null, null, OutingLimits.PageDefault)), store.Asked);
        store.Answer.SetResult("|");
    }
}
