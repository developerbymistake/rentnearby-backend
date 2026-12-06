using System.Diagnostics.Metrics;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Outings.Security;
using RentNearBy.Tests.Support;

namespace RentNearBy.Tests.Outings.Edge;

// The session-end bus with fakes for every failure it must survive: no connection, a throwing publish, a throwing or slow socket,
// a throwing local end, malformed payloads, and the sweep that heals a message that never arrived.
[Collection(ChatProcessStateCollection.Name)]
public class HubRevokeHardeningTests
{
    private sealed class Socket(string id, ClaimsPrincipal user, bool abortThrows = false) : HubCallerContext
    {
        public List<string>? Order { get; set; }
        public bool Aborted { get; private set; }
        public override string ConnectionId { get; } = id;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User { get; } = user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;

        public override void Abort()
        {
            Order?.Add("abort:" + ConnectionId);
            Aborted = true;
            if (abortThrows) throw new InvalidOperationException("abort failed");
        }
    }

    // Client(id) answers per socket: a delay, a throw or an instant send.
    private sealed class Hub(Func<string, Task> send) : IHubContext<ChatHub>
    {
        public List<string> Notified { get; } = [];
        public IHubClients Clients => new HubClients(this);
        public IGroupManager Groups => throw new NotSupportedException();
        internal Task Send(string id)
        {
            lock (Notified) Notified.Add(id);
            return send(id);
        }
    }

    private sealed class HubClients(Hub hub) : IHubClients
    {
        public IClientProxy Client(string connectionId) => new Proxy(hub, connectionId);
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class Proxy(Hub hub, string id) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => hub.Send(id);
    }

    private sealed class ThrowingLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => throw new InvalidOperationException("logger failed");
    }

    private static (HubConnectionRegistry Registry, Guid User, Socket[] Sockets) Sockets(int count, bool firstAbortThrows = false)
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var sockets = Enumerable.Range(1, count).Select(i => new Socket("c" + i, HubKit.Seeker(user), firstAbortThrows && i == 1)).ToArray();
        foreach (var s in sockets) registry.AddOrEvict(user, s);
        return (registry, user, sockets);
    }

    private static LocalSessionEnder Ender(HubConnectionRegistry registry, Hub hub, TimeSpan? wait = null)
        => new(registry, hub, NullLogger<LocalSessionEnder>.Instance) { NoticeWait = wait ?? TimeSpan.FromMilliseconds(150) };

    private static RedisHubRevokeBus Bus(LocalSessionEnder ender, Func<string, Task<bool>> transport)
        => new("localhost:1", "t", ender, NullLogger<RedisHubRevokeBus>.Instance) { Transport = transport };

    private static long Failures(Action act, out List<string> causes)
    {
        long total = 0;
        var seen = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == ChatMetrics.MeterName && i.Name == "hub.revoke.publish_failed") l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((_, v, tags, _) =>
        {
            Interlocked.Add(ref total, v);
            foreach (var t in tags) if (t.Key == "cause") lock (seen) seen.Add((string)t.Value!);
        });
        listener.Start();
        act();
        causes = seen;
        return Interlocked.Read(ref total);
    }

    [Fact]
    public async Task A_slow_socket_does_not_hold_the_others_and_every_socket_is_aborted()
    {
        var (registry, user, sockets) = Sockets(3);
        var hub = new Hub(id => id == "c1" ? Task.Delay(Timeout.Infinite) : Task.CompletedTask);

        var started = DateTime.UtcNow;
        await Ender(registry, hub).EndAsync(user, "loggedOut");

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
        Assert.Equal(["c1", "c2", "c3"], hub.Notified.Order());
        Assert.All(sockets, s => Assert.True(s.Aborted));
    }

    [Fact]
    public async Task A_notice_that_throws_still_aborts_the_socket()
    {
        var (registry, user, sockets) = Sockets(2);
        var hub = new Hub(id => id == "c1" ? Task.FromException(new IOException("gone")) : Task.CompletedTask);

        await Ender(registry, hub).EndAsync(user, "loggedOut");

        Assert.All(sockets, s => Assert.True(s.Aborted));
    }

    [Fact]
    public async Task An_abort_that_throws_does_not_stop_the_other_aborts()
    {
        var (registry, user, sockets) = Sockets(3, firstAbortThrows: true);

        await Ender(registry, new Hub(_ => Task.CompletedTask)).EndAsync(user, "loggedOut");

        Assert.All(sockets, s => Assert.True(s.Aborted));
    }

    [Fact]
    public async Task The_other_user_keeps_his_sockets()
    {
        var (registry, user, _) = Sockets(1);
        var other = Guid.NewGuid();
        var kept = new Socket("k1", HubKit.Seeker(other));
        registry.AddOrEvict(other, kept);

        await Ender(registry, new Hub(_ => Task.CompletedTask)).EndAsync(user, "loggedOut");

        Assert.False(kept.Aborted);
    }

    [Fact]
    public async Task With_no_redis_connection_the_local_sockets_end_and_the_failed_publish_is_counted_once_without_a_retry()
    {
        var (registry, user, sockets) = Sockets(2);
        var attempts = 0;
        var bus = Bus(Ender(registry, new Hub(_ => Task.CompletedTask)), _ => { Interlocked.Increment(ref attempts); return Task.FromResult(false); });
        List<string> causes = [];

        var failures = Failures(() => bus.PublishAsync(user, "loggedOut").GetAwaiter().GetResult(), out causes);

        Assert.All(sockets, s => Assert.True(s.Aborted));
        Assert.Equal(1, attempts);
        Assert.Equal(1, failures);
        Assert.Contains("not_connected", causes);
    }

    [Fact]
    public async Task A_publish_that_throws_is_counted_once_and_never_thrown()
    {
        var (registry, user, sockets) = Sockets(1);
        var attempts = 0;
        var bus = Bus(Ender(registry, new Hub(_ => Task.CompletedTask)), _ => { Interlocked.Increment(ref attempts); throw new TimeoutException(); });
        List<string> causes = [];

        var failures = Failures(() => bus.PublishAsync(user, "loggedOut").GetAwaiter().GetResult(), out causes);

        Assert.True(sockets[0].Aborted);
        Assert.Equal(1, attempts);
        Assert.Equal(1, failures);
        Assert.Contains("error", causes);
    }

    [Fact]
    public async Task A_publish_that_works_is_sent_once_and_not_counted_as_a_failure()
    {
        var (registry, user, _) = Sockets(1);
        var sent = new List<string>();
        var bus = Bus(Ender(registry, new Hub(_ => Task.CompletedTask)), m => { sent.Add(m); return Task.FromResult(true); });
        List<string> causes = [];

        var failures = Failures(() => bus.PublishAsync(user, "loggedOut").GetAwaiter().GetResult(), out causes);

        Assert.Single(sent);
        Assert.Equal(0, failures);
        Assert.Empty(causes);
    }

    [Fact]
    public async Task A_local_end_that_throws_does_not_stop_the_publish_to_the_other_instances()
    {
        var (registry, user, _) = Sockets(1);
        var ender = new LocalSessionEnder(registry, new Hub(_ => throw new IOException("gone")), new ThrowingLogger<LocalSessionEnder>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => ender.EndAsync(user, "x"));
        var sent = new List<string>();
        var bus = Bus(ender, m => { sent.Add(m); return Task.FromResult(true); });

        await bus.PublishAsync(user, "loggedOut");

        Assert.Single(sent);
        Assert.True(RedisHubRevokeBus.TryDecode(sent[0], out var decoded, out var origin, out var reason));
        Assert.Equal((user, bus.Origin, "loggedOut"), (decoded, origin, reason));
    }

    [Fact]
    public async Task A_foreign_message_closes_the_local_sockets_and_the_own_echo_is_ignored()
    {
        var (registry, user, sockets) = Sockets(2);
        var hub = new Hub(_ => Task.CompletedTask);
        var bus = Bus(Ender(registry, hub), _ => Task.FromResult(true));

        await bus.OnMessageAsync(RedisHubRevokeBus.Encode(user, bus.Origin, "loggedOut"));
        Assert.All(sockets, s => Assert.False(s.Aborted));
        Assert.Empty(hub.Notified);

        await bus.OnMessageAsync(RedisHubRevokeBus.Encode(user, Guid.NewGuid().ToString("N"), "a|b"));
        Assert.All(sockets, s => Assert.True(s.Aborted));
        Assert.Equal(2, hub.Notified.Count);
    }

    [Fact]
    public async Task A_message_whose_local_end_throws_never_escapes_the_subscription_handler()
    {
        var (registry, user, _) = Sockets(1);
        var ender = new LocalSessionEnder(registry, new Hub(_ => throw new IOException("gone")), new ThrowingLogger<LocalSessionEnder>());
        var bus = new RedisHubRevokeBus("localhost:1", "t", ender, NullLogger<RedisHubRevokeBus>.Instance);

        await bus.OnMessageAsync(RedisHubRevokeBus.Encode(user, Guid.NewGuid().ToString("N"), "loggedOut"));
    }

    [Fact]
    public void The_payload_is_decoded_strictly_and_a_reason_with_a_bar_survives()
    {
        var user = Guid.NewGuid();
        var origin = Guid.NewGuid().ToString("N");

        Assert.True(RedisHubRevokeBus.TryDecode(RedisHubRevokeBus.Encode(user, origin, "a|b|c"), out var u, out var o, out var r));
        Assert.Equal((user, origin, "a|b|c"), (u, o, r));
        Assert.True(RedisHubRevokeBus.TryDecode(RedisHubRevokeBus.Encode(user, origin, ""), out _, out _, out var empty));
        Assert.Equal("", empty);

        var badOrigins = new[] { new string('z', 32), new string('a', 31) + "-", Guid.NewGuid().ToString("D")[..32], new string(' ', 32) };
        foreach (var bad in badOrigins)
            Assert.False(RedisHubRevokeBus.TryDecode(user.ToString("N") + "|" + bad + "|r", out _, out _, out _), bad);
        Assert.False(RedisHubRevokeBus.TryDecode(user.ToString("N") + "|loggedOut", out _, out _, out _));
        Assert.False(RedisHubRevokeBus.TryDecode(user.ToString("D") + "|" + origin + "|r", out _, out _, out _));
        Assert.False(RedisHubRevokeBus.TryDecode("", out _, out _, out _));
        Assert.False(RedisHubRevokeBus.TryDecode(null, out _, out _, out _));
    }

    [Fact]
    public async Task The_evicted_client_is_told_before_its_socket_is_aborted()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var clients = new RecordingCallerClients();
        var sockets = Enumerable.Range(1, 6).Select(i => new Socket("c" + i, HubKit.Seeker(user))).ToList();
        var order = new List<string>();
        sockets.ForEach(s => s.Order = order);

        foreach (var s in sockets)
        {
            var hub = new ChatHub(registry) { Context = s, Groups = new HubGroupLog(), Clients = new OrderClients(order) };
            await hub.OnConnectedAsync();
        }

        Assert.True(sockets[0].Aborted);
        Assert.Equal(["notice:c1", "abort:c1"], order);
    }

    // Records the eviction notice and, from the socket's Abort, the abort, in the order they happen.
    private sealed class OrderClients(List<string> order) : IHubCallerClients
    {
        public IClientProxy Client(string connectionId) => new OrderProxy(order, connectionId);
        public IClientProxy Caller => throw new NotSupportedException();
        public IClientProxy Others => throw new NotSupportedException();
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy OthersInGroup(string groupName) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class OrderProxy(List<string> order, string id) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            order.Add("notice:" + id);
            return Task.CompletedTask;
        }
    }

    // ---- sweep ----

    private sealed class FakeSessions(Func<IReadOnlyCollection<Guid>, Task<IReadOnlySet<Guid>?>> inactive) : ISessionCache
    {
        public int Calls;
        public readonly List<int> BatchSizes = [];
        public readonly List<Guid> Asked = [];

        public Task<Guid?> GetAsync(Guid sessionId, CancellationToken ct = default) => throw new NotSupportedException("the sweep must not look up per session");

        public Task<IReadOnlySet<Guid>?> InactiveAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct = default)
        {
            Calls++;
            BatchSizes.Add(sessionIds.Count);
            Asked.AddRange(sessionIds);
            return inactive(sessionIds);
        }

        public Task RemoveAsync(Guid sessionId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveUserAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static Task<IReadOnlySet<Guid>?> Dead(params Guid[] ids) => Task.FromResult<IReadOnlySet<Guid>?>(ids.ToHashSet());

    private static ClaimsPrincipal WithSession(Guid user, Guid session, string? actor = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user.ToString()), new("session_id", session.ToString()) };
        if (actor is not null) claims.Add(new Claim("actor_type", actor));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static HubSessionSweeper Sweeper(HubConnectionRegistry registry, FakeSessions sessions, Hub hub, LocalSessionEnder? ender = null)
    {
        var scopes = new ServiceCollection().AddSingleton<ISessionCache>(sessions).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new HubSessionSweeper(registry, scopes, ender ?? Ender(registry, hub), NullLogger<HubSessionSweeper>.Instance);
    }

    // Two consecutive successful sweeps are needed to end a session; returns the second sweep's result.
    private static async Task<IReadOnlyCollection<Guid>> TwiceAsync(HubSessionSweeper sweeper)
    {
        Assert.Empty(await sweeper.SweepOnceAsync(CancellationToken.None));
        return await sweeper.SweepOnceAsync(CancellationToken.None);
    }

    private static long Healed(Action act)
    {
        long total = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == ChatMetrics.MeterName && i.Name == "hub.revoke.healed") l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((_, v, _, _) => Interlocked.Add(ref total, v));
        listener.Start();
        act();
        return Interlocked.Read(ref total);
    }

    [Fact]
    public async Task The_sweep_ends_the_sockets_of_a_dead_session_and_leaves_live_and_admin_ones()
    {
        var registry = new HubConnectionRegistry();
        Guid deadUser = Guid.NewGuid(), liveUser = Guid.NewGuid(), adminUser = Guid.NewGuid();
        Guid dead = Guid.NewGuid(), live = Guid.NewGuid(), admin = Guid.NewGuid();
        var gone = new Socket("r1", WithSession(deadUser, dead));
        var kept = new Socket("l1", WithSession(liveUser, live));
        var adminSocket = new Socket("a1", WithSession(adminUser, admin, "admin"));
        registry.AddOrEvict(deadUser, gone);
        registry.AddOrEvict(liveUser, kept);
        registry.AddOrEvict(adminUser, adminSocket);
        var sessions = new FakeSessions(_ => Dead(dead));
        var hub = new Hub(_ => Task.CompletedTask);

        var ended = await TwiceAsync(Sweeper(registry, sessions, hub));

        Assert.Equal([deadUser], ended);
        Assert.True(gone.Aborted);
        Assert.Equal(["r1"], hub.Notified);
        Assert.False(kept.Aborted);
        Assert.False(adminSocket.Aborted);
        Assert.DoesNotContain(admin, sessions.Asked);
    }

    [Fact]
    public async Task One_dead_session_of_a_user_with_two_devices_ends_only_that_device_and_does_not_tell_the_live_one()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        Guid deadSession = Guid.NewGuid(), liveSession = Guid.NewGuid();
        var oldPhone = new Socket("old", WithSession(user, deadSession));
        var newPhone = new Socket("new", WithSession(user, liveSession));
        registry.AddOrEvict(user, oldPhone);
        registry.AddOrEvict(user, newPhone);
        var hub = new Hub(_ => Task.CompletedTask);

        var ended = await TwiceAsync(Sweeper(registry, new FakeSessions(_ => Dead(deadSession)), hub));

        Assert.Equal([user], ended);
        Assert.True(oldPhone.Aborted);
        Assert.False(newPhone.Aborted);
        Assert.Equal(["old"], hub.Notified);
    }

    [Fact]
    public async Task Several_sockets_of_one_dead_session_all_end_and_the_lookup_is_one_id_per_distinct_session()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var session = Guid.NewGuid();
        var a = new Socket("a", WithSession(user, session));
        var b = new Socket("b", WithSession(user, session));
        registry.AddOrEvict(user, a);
        registry.AddOrEvict(user, b);
        var other = Guid.NewGuid();
        registry.AddOrEvict(other, new Socket("o", WithSession(other, Guid.NewGuid())));
        var sessions = new FakeSessions(_ => Dead(session));

        await TwiceAsync(Sweeper(registry, sessions, new Hub(_ => Task.CompletedTask)));

        Assert.True(a.Aborted && b.Aborted);
        Assert.Equal(2, sessions.Calls);
        Assert.Equal([2, 2], sessions.BatchSizes);
    }

    [Fact]
    public async Task The_whole_instance_is_one_lookup_call_however_many_sockets_it_holds()
    {
        var registry = new HubConnectionRegistry();
        for (var i = 0; i < 1200; i++)
        {
            var user = Guid.NewGuid();
            registry.AddOrEvict(user, new Socket("s" + i, WithSession(user, Guid.NewGuid())));
        }
        var sessions = new FakeSessions(_ => Dead());

        var ended = await Sweeper(registry, sessions, new Hub(_ => Task.CompletedTask)).SweepOnceAsync(CancellationToken.None);

        Assert.Empty(ended);
        Assert.Equal(1, sessions.Calls);
        Assert.Equal([1200], sessions.BatchSizes);
    }

    [Fact]
    public async Task An_unhealthy_cache_layer_or_a_failed_lookup_ends_nothing()
    {
        foreach (var answer in new Func<IReadOnlyCollection<Guid>, Task<IReadOnlySet<Guid>?>>[]
                 { _ => Task.FromResult<IReadOnlySet<Guid>?>(null), _ => throw new TimeoutException() })
        {
            var registry = new HubConnectionRegistry();
            var user = Guid.NewGuid();
            var socket = new Socket("s", WithSession(user, Guid.NewGuid()));
            registry.AddOrEvict(user, socket);

            var ended = await Sweeper(registry, new FakeSessions(answer), new Hub(_ => Task.CompletedTask)).SweepOnceAsync(CancellationToken.None);

            Assert.Empty(ended);
            Assert.False(socket.Aborted);
        }
    }

    [Fact]
    public async Task A_session_whose_end_throws_does_not_stop_the_others_and_only_successes_are_counted_as_healed()
    {
        var registry = new HubConnectionRegistry();
        Guid u1 = Guid.NewGuid(), u2 = Guid.NewGuid();
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid();
        var first = new Socket("x1", WithSession(u1, s1));
        var second = new Socket("x2", WithSession(u2, s2));
        registry.AddOrEvict(u1, first);
        registry.AddOrEvict(u2, second);
        var ender = new LocalSessionEnder(registry, new Hub(id => id == "x1" ? throw new IOException("gone") : Task.CompletedTask),
            new ThrowingLogger<LocalSessionEnder>());
        var sweeper = Sweeper(registry, new FakeSessions(_ => Dead(s1, s2)), new Hub(_ => Task.CompletedTask), ender);
        IReadOnlyCollection<Guid> ended = [];

        var healed = Healed(() => ended = TwiceAsync(sweeper).GetAwaiter().GetResult());

        Assert.Equal([u2], ended);
        Assert.Equal(1, healed);
        Assert.True(second.Aborted);
        Assert.False(first.Aborted);
    }

    [Fact]
    public async Task Healed_counts_each_ended_session_after_it_succeeded()
    {
        var registry = new HubConnectionRegistry();
        Guid u1 = Guid.NewGuid(), u2 = Guid.NewGuid();
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid();
        registry.AddOrEvict(u1, new Socket("x1", WithSession(u1, s1)));
        registry.AddOrEvict(u2, new Socket("x2", WithSession(u2, s2)));
        var sweeper = Sweeper(registry, new FakeSessions(_ => Dead(s1, s2)), new Hub(_ => Task.CompletedTask));
        IReadOnlyCollection<Guid> ended = [];

        var healed = Healed(() => ended = TwiceAsync(sweeper).GetAwaiter().GetResult());

        Assert.Equal(2, healed);
        Assert.Equal(2, ended.Count);
    }

    private static (HubConnectionRegistry Registry, Socket Socket, Guid User, Guid Session) OneSocket()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var session = Guid.NewGuid();
        var socket = new Socket("s", WithSession(user, session));
        registry.AddOrEvict(user, socket);
        return (registry, socket, user, session);
    }

    [Fact]
    public async Task A_session_dead_on_one_sweep_only_is_not_ended()
    {
        var (registry, socket, _, session) = OneSocket();
        var sweeper = Sweeper(registry, new FakeSessions(_ => Dead(session)), new Hub(_ => Task.CompletedTask));

        Assert.Empty(await sweeper.SweepOnceAsync(CancellationToken.None));
        Assert.False(socket.Aborted);
    }

    [Fact]
    public async Task A_session_dead_on_two_consecutive_sweeps_is_ended()
    {
        var (registry, socket, user, session) = OneSocket();
        var sweeper = Sweeper(registry, new FakeSessions(_ => Dead(session)), new Hub(_ => Task.CompletedTask));

        Assert.Equal([user], await TwiceAsync(sweeper));
        Assert.True(socket.Aborted);
    }

    [Fact]
    public async Task A_session_dead_then_alive_is_cleared_and_must_be_dead_twice_again()
    {
        var (registry, socket, _, session) = OneSocket();
        var answers = new Queue<Task<IReadOnlySet<Guid>?>>([Dead(session), Dead(), Dead(session)]);
        var sweeper = Sweeper(registry, new FakeSessions(_ => answers.Dequeue()), new Hub(_ => Task.CompletedTask));

        for (var i = 0; i < 3; i++) Assert.Empty(await sweeper.SweepOnceAsync(CancellationToken.None));
        Assert.False(socket.Aborted);
    }

    [Fact]
    public async Task A_failed_or_null_lookup_between_two_dead_answers_neither_counts_nor_clears()
    {
        var (registry, socket, user, session) = OneSocket();
        var answers = new Queue<Func<Task<IReadOnlySet<Guid>?>>>([() => Dead(session), () => Task.FromResult<IReadOnlySet<Guid>?>(null), () => throw new TimeoutException(), () => Dead(session)]);
        var sweeper = Sweeper(registry, new FakeSessions(_ => answers.Dequeue()()), new Hub(_ => Task.CompletedTask));

        for (var i = 0; i < 3; i++) Assert.Empty(await sweeper.SweepOnceAsync(CancellationToken.None));
        Assert.False(socket.Aborted);
        Assert.Equal([user], await sweeper.SweepOnceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Ending_runs_with_bounded_parallelism_inside_a_time_budget_and_the_rest_waits_for_the_next_tick()
    {
        var registry = new HubConnectionRegistry();
        var sessions = new List<Guid>();
        for (var i = 0; i < 40; i++)
        {
            var user = Guid.NewGuid();
            var session = Guid.NewGuid();
            sessions.Add(session);
            registry.AddOrEvict(user, new Socket("s" + i, WithSession(user, session)));
        }
        var release = new TaskCompletionSource();
        var hub = new Hub(_ => release.Task);
        var ender = Ender(registry, hub, TimeSpan.FromMinutes(5));
        var sweeper = Sweeper(registry, new FakeSessions(_ => Dead(sessions.ToArray())), hub, ender);
        sweeper.Budget = TimeSpan.FromMilliseconds(300);
        await sweeper.SweepOnceAsync(CancellationToken.None);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var ended = await sweeper.SweepOnceAsync(CancellationToken.None);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Empty(ended);
        Assert.Equal(HubSessionSweeper.CloseParallelism, hub.Notified.Count);
        release.SetResult();
    }

    [Fact]
    public void The_sweep_runs_about_every_minute_with_jitter()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), HubSessionSweeper.Every);
        Assert.True(HubSessionSweeper.Jitter > TimeSpan.Zero);
    }

    [Theory]
    [InlineData("")]
    [InlineData("localhost:1")]
    public void The_sweep_is_registered_with_and_without_a_redis_backplane(string backplane)
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [RentNearBy.Api.Extensions.EdgeExtensions.BackplaneConnectionKey] = backplane }).Build();
        var services = new ServiceCollection();

        RentNearBy.Api.Extensions.EdgeExtensions.AddEdge(services, config);

        Assert.Contains(services, d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) && d.ImplementationType == typeof(HubSessionSweeper));
    }
}
