using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Hubs;
using RentNearBy.Api.Services;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Outings;

namespace RentNearBy.Tests.Outings.Join;

// VR1-11 (R-M18): every hint method only enqueues and returns at once; the hub send (and the Redis gate of watch hints) runs on
// the background reader, failures are logged and never thrown. VR1-14 (R-M11): watch hints coalesce per (trip, scope): ten in
// one window = one send now + one trailing send at the end of the window.
public class LiveHintQueueTests
{
    private static (BuddyLiveHints Hints, GatedHub Hub) Build()
    {
        var hub = new GatedHub();
        var gate = new LiveHintGate(new MemoryCache(new MemoryCacheOptions()), NullLogger<LiveHintGate>.Instance);
        return (new BuddyLiveHints(hub, gate, NullLogger<BuddyLiveHints>.Instance), hub);
    }

    private static async Task WaitForAsync(Func<bool> done, int ms)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!done() && DateTime.UtcNow < until) await Task.Delay(20);
    }

    [Fact]
    public async Task Hint_methods_return_before_the_hub_send_finishes()
    {
        var (hints, hub) = Build();
        await hints.StartAsync(CancellationToken.None);
        try
        {
            hub.Hold();
            var users = new[] { Guid.NewGuid() };
            var trip = Guid.NewGuid();
            var calls = new[]
            {
                hints.PlanChangedAsync(trip, OutingLive.Members, users),
                hints.PlanWatchersAsync(trip, OutingLive.Places),
                hints.SocialChangedAsync("friends", users),
                hints.TripViewChangedAsync(trip, users),
                hints.TripExpensesChangedAsync(trip, 3, users),
            };
            Assert.All(calls, c => Assert.True(c.IsCompletedSuccessfully));
            await WaitForAsync(() => hub.Started >= 1, 2000);
            Assert.Equal(0, hub.Sent.Count);

            hub.Release();
            await WaitForAsync(() => hub.Sent.Count >= 5, 3000);
            Assert.Equal(5, hub.Sent.Count);
            Assert.Contains(hub.Sent, s => s.Target == OutingLive.WatchGroup(trip));
        }
        finally
        {
            hub.Release();
            await hints.StopAsync(CancellationToken.None);
        }
    }

    // The app drops an expense hint whose balancesVersion it already knows, so a request hint must not carry one.
    [Fact]
    public async Task A_request_hint_is_the_expense_event_without_a_balances_version()
    {
        var (hints, hub) = Build();
        await hints.StartAsync(CancellationToken.None);
        try
        {
            var trip = Guid.NewGuid();
            await hints.TripExpenseRequestsChangedAsync(trip, [Guid.NewGuid()]);
            await WaitForAsync(() => hub.Sent.Count >= 1, 3000);
            Assert.Equal(BuddyLiveHints.TripExpensesChanged, Assert.Single(hub.Sent).Event);
            Assert.Equal($"{{\"tripId\":\"{trip}\"}}", System.Text.Json.JsonSerializer.Serialize(Assert.Single(hub.Payloads)));
        }
        finally
        {
            await hints.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_failing_hub_is_logged_never_thrown_and_later_hints_still_go_out()
    {
        var (hints, hub) = Build();
        await hints.StartAsync(CancellationToken.None);
        try
        {
            hub.FailNext = true;
            await hints.PlanChangedAsync(null, OutingLive.Friends, [Guid.NewGuid()]);
            await hints.PlanChangedAsync(null, OutingLive.Friends, [Guid.NewGuid()]);
            await WaitForAsync(() => hub.Sent.Count >= 1, 3000);
            Assert.Single(hub.Sent);
        }
        finally
        {
            await hints.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Ten_watcher_hints_in_one_window_send_one_now_and_one_trailing()
    {
        var (hints, hub) = Build();
        await hints.StartAsync(CancellationToken.None);
        try
        {
            var trip = Guid.NewGuid();
            for (var i = 0; i < 10; i++) await hints.PlanWatchersAsync(trip, OutingLive.Places);
            await WaitForAsync(() => hub.Sent.Count >= 1, 2000);
            await Task.Delay(1000);
            Assert.Single(hub.Sent);

            await WaitForAsync(() => hub.Sent.Count >= 2, OutingRateLimits.HintGateMilliseconds + 3000);
            await Task.Delay(500);
            Assert.Equal(2, hub.Sent.Count);
            Assert.All(hub.Sent, s => Assert.Equal(OutingLive.WatchGroup(trip), s.Target));
        }
        finally
        {
            await hints.StopAsync(CancellationToken.None);
        }
    }

    // A hub whose sends can be held open (a slow socket) or fail once.
    private sealed class GatedHub : IHubContext<ChatHub>
    {
        internal TaskCompletionSource Gate = Opened();
        internal int StartedCount;

        public GatedHub()
        {
            Clients = new GatedClients(this);
        }

        public System.Collections.Concurrent.ConcurrentQueue<(string Target, string Event)> Sent { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<object?> Payloads { get; } = new();
        public int Started => StartedCount;
        public bool FailNext { get; set; }

        private static TaskCompletionSource Opened()
        {
            var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            t.SetResult();
            return t;
        }

        public void Hold() => Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => Gate.TrySetResult();

        public IHubClients Clients { get; }
        public IGroupManager Groups { get; } = new NoGroups();
    }

    private sealed class Proxy(GatedHub hub, string target) : IClientProxy
    {
        public async Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref hub.StartedCount);
            await hub.Gate.Task;
            if (hub.FailNext)
            {
                hub.FailNext = false;
                throw new InvalidOperationException("socket gone");
            }
            hub.Payloads.Enqueue(args.Length > 0 ? args[0] : null);
            hub.Sent.Enqueue((target, method));
        }
    }

    private sealed class GatedClients(GatedHub hub) : IHubClients
    {
        public IClientProxy All => new Proxy(hub, "all");
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new Proxy(hub, "allExcept");
        public IClientProxy Client(string connectionId) => new Proxy(hub, connectionId);
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new Proxy(hub, "clients");
        public IClientProxy Group(string groupName) => new Proxy(hub, groupName);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new Proxy(hub, groupName);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => new Proxy(hub, string.Join(",", groupNames));
        public IClientProxy User(string userId) => new Proxy(hub, "user:" + userId);
        public IClientProxy Users(IReadOnlyList<string> userIds) => new Proxy(hub, "users");
    }

    private sealed class NoGroups : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
