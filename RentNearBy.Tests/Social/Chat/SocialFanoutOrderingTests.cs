using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Outings.Security;

namespace RentNearBy.Tests.Social.Chat;

// BE-FANOUT: per-room order, retry then resync, overflow resync (once), drain and restart hint on shutdown. Fake hub, no clock, no DB.
[Collection(RentNearBy.Tests.Support.ChatProcessStateCollection.Name)]
public class SocialFanoutOrderingTests
{
    private sealed record Sent(string Target, string Event, object? Arg);

    // Records every send; onSend can delay or fail a send (it gets the token of that send).
    private sealed class ScriptedHub(Func<Sent, CancellationToken, Task>? onSend = null) : IHubContext<ChatHub>
    {
        private readonly Func<Sent, CancellationToken, Task>? _onSend = onSend;
        private readonly object _lock = new();
        private readonly List<Sent> _log = [];

        public IHubClients Clients => new ClientsFake(this);
        public IGroupManager Groups { get; } = new HubGroupLog();

        public List<Sent> Log { get { lock (_lock) return [.. _log]; } }

        public List<Sent> Of(string ev) => Log.Where(s => s.Event == ev).ToList();

        private sealed class ClientsFake(ScriptedHub hub) : IHubClients
        {
            private sealed class Proxy(ScriptedHub hub, string target) : IClientProxy
            {
                public async Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
                {
                    var sent = new Sent(target, method, args.Length > 0 ? args[0] : null);
                    if (hub._onSend is { } hook) await hook(sent, cancellationToken);
                    lock (hub._lock) hub._log.Add(sent);
                }
            }

            public IClientProxy All => new Proxy(hub, "all");
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new Proxy(hub, "allExcept");
            public IClientProxy Client(string connectionId) => new Proxy(hub, connectionId);
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new Proxy(hub, "clients:" + string.Join(",", connectionIds));
            public IClientProxy Group(string groupName) => new Proxy(hub, groupName);
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new Proxy(hub, groupName);
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => new Proxy(hub, string.Join(",", groupNames));
            public IClientProxy User(string userId) => new Proxy(hub, "u");
            public IClientProxy Users(IReadOnlyList<string> userIds) => new Proxy(hub, "us");
        }
    }

    private static readonly SocialSendOptions NoWait = new() { Delay = (_, _) => Task.CompletedTask };

    private static SocialFlushQueue Queue(ScriptedHub hub, SocialFlushOptions? options = null, SocialSendOptions? send = null, HubConnectionRegistry? registry = null)
        => new(new SocialHubEvents(hub, NullLogger<SocialHubEvents>.Instance, send ?? NoWait, registry), NullLogger<SocialFlushQueue>.Instance, null, options);

    private static HubConnectionRegistry RegistryWith(params string[] connectionIds)
    {
        var registry = new HubConnectionRegistry();
        foreach (var id in connectionIds) registry.Add(Guid.NewGuid(), new HubCaller(id, HubKit.Seeker(Guid.NewGuid())));
        return registry;
    }

    private static async Task WaitAsync(Func<bool> done, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!done() && DateTime.UtcNow < deadline) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(done(), "condition not reached in time");
    }

    private static string Reason(object? arg) => JsonSerializer.SerializeToElement(arg).GetProperty("reason").GetString()!;

    private static int RetryAfter(object? arg) => JsonSerializer.SerializeToElement(arg).GetProperty("retryAfterMs").GetInt32();

    [Fact]
    public async Task Two_flushes_of_one_user_are_delivered_in_enqueue_order_even_when_the_first_send_is_slow_and_the_room_keys_differ()
    {
        var hub = new ScriptedHub(async (s, ct) => { if (s.Event == "A") await Task.Delay(200, ct); });
        using var queue = Queue(hub, new SocialFlushOptions { Shards = 4 });
        var user = Guid.NewGuid();
        await queue.StartAsync(TestContext.Current.CancellationToken);

        await queue.SendAsync([new SocialHubEvent(user, "A", 1, Guid.NewGuid())]); // message with a RoomKey
        await queue.SendAsync([new SocialHubEvent(user, "B", 2)]);                  // unread without one
        await WaitAsync(() => hub.Log.Count == 2);
        await queue.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["A", "B"], hub.Log.Where(s => s.Event is "A" or "B").Select(s => s.Event).ToList());
    }

    [Fact]
    public void The_shard_depends_on_the_user_only_never_on_the_room_key()
    {
        var user = Guid.NewGuid();
        var expected = SocialFlushQueue.ShardFor(user, 4);

        Assert.Equal(expected, SocialFlushQueue.ShardFor(user, 4));
        Assert.All(Enumerable.Range(0, 50), _ => Assert.Equal(expected, SocialFlushQueue.ShardFor(new SocialHubEvent(user, "e", 1, Guid.NewGuid()).UserId, 4)));
        Assert.InRange(expected, 0, 3);
    }

    [Fact]
    public async Task A_down_hub_with_many_distinct_payloads_costs_one_retry_budget_and_one_resync()
    {
        var attempts = 0;
        var hub = new ScriptedHub((s, _) => s.Event == "e" ? throw new InvalidOperationException(Interlocked.Increment(ref attempts).ToString()) : Task.CompletedTask);
        var events = new SocialHubEvents(hub, NullLogger<SocialHubEvents>.Instance, NoWait);
        var users = Enumerable.Range(0, 150).Select(_ => Guid.NewGuid()).ToList();

        var ok = await events.SendNowAsync(users.Select(u => new SocialHubEvent(u, "e", new { u })).ToList());

        Assert.False(ok);
        Assert.Equal(4, attempts); // only the first batch is tried; the other 149 are not
        var resync = Assert.Single(hub.Of(SocialHubEventNames.DmResync));
        Assert.All(users, u => Assert.Contains(SocialHubEventNames.Group(u), resync.Target));
    }

    [Fact]
    public async Task Every_event_of_a_many_shard_flush_is_delivered_once()
    {
        var hub = new ScriptedHub();
        using var queue = Queue(hub, new SocialFlushOptions { Shards = 4 });
        Assert.Equal(4, queue.ShardCount);
        await queue.StartAsync(TestContext.Current.CancellationToken);

        await queue.SendAsync(Enumerable.Range(0, 200).Select(i => new SocialHubEvent(Guid.NewGuid(), "e", i)).ToList());
        await WaitAsync(() => hub.Of("e").Count == 200);
        await queue.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(200, hub.Of("e").Count);
    }

    [Fact]
    public async Task A_failing_send_is_retried_three_times_then_the_groups_get_a_resync()
    {
        long failed = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == ChatMetrics.MeterName && i.Name == "chat.event.failed") l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((_, v, _, _) => Interlocked.Add(ref failed, v));
        listener.Start();

        var hub = new ScriptedHub((s, _) => s.Event == "e" ? throw new InvalidOperationException("hub down") : Task.CompletedTask);
        using var queue = Queue(hub, new SocialFlushOptions { Shards = 1 });
        var payload = new { n = 1 };
        var users = new[] { Guid.NewGuid(), Guid.NewGuid() };
        await queue.StartAsync(TestContext.Current.CancellationToken);

        await queue.SendAsync(users.Select(u => new SocialHubEvent(u, "e", payload)).ToList());
        await WaitAsync(() => hub.Of(SocialHubEventNames.DmResync).Count == 1);
        await queue.StopAsync(TestContext.Current.CancellationToken);

        Assert.Empty(hub.Of("e")); // never logged: every attempt threw; attempts = 1 + 3 retries
        var resync = hub.Of(SocialHubEventNames.DmResync).First(s => Reason(s.Arg) == DmResyncReasons.Overflow);
        Assert.All(users, u => Assert.Contains(SocialHubEventNames.Group(u), resync.Target));
        Assert.True(Interlocked.Read(ref failed) >= 2);
    }

    [Fact]
    public async Task A_send_is_attempted_four_times_in_all()
    {
        var attempts = 0;
        var hub = new ScriptedHub((s, _) => s.Event == "e" ? throw new InvalidOperationException(Interlocked.Increment(ref attempts).ToString()) : Task.CompletedTask);
        var events = new SocialHubEvents(hub, NullLogger<SocialHubEvents>.Instance, NoWait);

        var ok = await events.SendNowAsync([new SocialHubEvent(Guid.NewGuid(), "e", 1)]);

        Assert.False(ok);
        Assert.Equal(4, attempts);
        Assert.Single(hub.Of(SocialHubEventNames.DmResync));
    }

    [Fact]
    public async Task A_send_that_works_on_the_second_try_needs_no_resync()
    {
        var attempts = 0;
        var hub = new ScriptedHub((s, _) => s.Event == "e" && Interlocked.Increment(ref attempts) == 1 ? throw new InvalidOperationException("blip") : Task.CompletedTask);
        var events = new SocialHubEvents(hub, NullLogger<SocialHubEvents>.Instance, NoWait);

        Assert.True(await events.SendNowAsync([new SocialHubEvent(Guid.NewGuid(), "e", 1)]));
        Assert.Single(hub.Of("e"));
        Assert.Empty(hub.Of(SocialHubEventNames.DmResync));
    }

    [Fact]
    public async Task Overflow_raises_exactly_one_resync_for_the_hurt_users()
    {
        var hub = new ScriptedHub();
        using var queue = Queue(hub, new SocialFlushOptions
        {
            Shards = 1, ShardCapacity = 2, OverflowPoll = TimeSpan.FromMilliseconds(10), OverflowMinInterval = TimeSpan.FromMinutes(1),
        });
        var users = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < users.Length; i++) await queue.SendAsync([new SocialHubEvent(users[i], "e", i)]);

        await queue.StartAsync(TestContext.Current.CancellationToken);
        await WaitAsync(() => hub.Of("e").Count == 2 && hub.Of(SocialHubEventNames.DmResync).Count >= 1);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await queue.StopAsync(TestContext.Current.CancellationToken);

        var overflow = hub.Of(SocialHubEventNames.DmResync).Where(s => Reason(s.Arg) == DmResyncReasons.Overflow).ToList();
        Assert.Single(overflow);
        Assert.All(users.Take(3), u => Assert.Contains(SocialHubEventNames.Group(u), overflow[0].Target));
        Assert.DoesNotContain(SocialHubEventNames.Group(users[4]), overflow[0].Target);
    }

    [Fact]
    public async Task Shutdown_drains_pending_events_then_emits_one_restart_hint_to_this_instance_only()
    {
        var hub = new ScriptedHub();
        using var queue = Queue(hub, new SocialFlushOptions { Shards = 4 }, registry: RegistryWith("c1", "c2"));
        await queue.StartAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 50; i++) await queue.SendAsync([new SocialHubEvent(Guid.NewGuid(), "e", i)]);

        await queue.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(50, hub.Of("e").Count);
        var last = hub.Log[^1];
        Assert.Equal(SocialHubEventNames.DmResync, last.Event);
        Assert.StartsWith("clients:", last.Target);
        Assert.Contains("c1", last.Target);
        Assert.Contains("c2", last.Target);
        Assert.DoesNotContain(hub.Log, s => s.Target == "all");
        Assert.Equal(DmResyncReasons.Restart, Reason(last.Arg));
        Assert.InRange(RetryAfter(last.Arg), 0, 8000);
    }

    [Fact]
    public async Task A_stuck_hub_cannot_block_shutdown_past_the_drain_window()
    {
        var hub = new ScriptedHub(async (s, ct) => { if (s.Event == "e") await Task.Delay(Timeout.Infinite, ct); });
        using var queue = Queue(hub, new SocialFlushOptions { Shards = 1, DrainTimeout = TimeSpan.FromMilliseconds(150) },
            new SocialSendOptions { SendTimeout = TimeSpan.FromMinutes(1), Delay = (_, _) => Task.CompletedTask }, RegistryWith("c1"));
        await queue.StartAsync(TestContext.Current.CancellationToken);
        await queue.SendAsync([new SocialHubEvent(Guid.NewGuid(), "e", 1)]);
        await queue.SendAsync([new SocialHubEvent(Guid.NewGuid(), "e", 2)]);

        await queue.StopAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Contains(hub.Of(SocialHubEventNames.DmResync), s => s.Target.StartsWith("clients:") && Reason(s.Arg) == DmResyncReasons.Restart);
    }
}
