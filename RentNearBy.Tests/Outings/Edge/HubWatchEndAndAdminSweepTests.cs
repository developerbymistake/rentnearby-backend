using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Tests.Outings.Security;
using RentNearBy.Tests.Support;

namespace RentNearBy.Tests.Outings.Edge;

// Cross-instance end of an outing watch (own Redis channel, origin tag) and the admin-socket sweep, against fakes. The Redis transport
// and the `= ANY(@ids)` admin statement (AdminSessionLiveness) are not run here: unproven locally, they need Redis / a database.
[Collection(ChatProcessStateCollection.Name)]
public class HubWatchEndAndAdminSweepTests
{
    private static readonly Guid Trip = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid OtherTrip = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    private sealed class Groups(params string[] throwFor) : IGroupManager
    {
        public readonly HubGroupLog Log = new();
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken ct = default) => Log.AddToGroupAsync(connectionId, groupName, ct);

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken ct = default)
            => throwFor.Contains(connectionId) ? throw new IOException("backplane") : Log.RemoveFromGroupAsync(connectionId, groupName, ct);
    }

    private sealed class Hub(IGroupManager groups) : IHubContext<ChatHub>
    {
        public IHubClients Clients => new HubClientsLog();
        public IGroupManager Groups => groups;
    }

    private sealed class Announcer(bool fail = false) : IWatchEndAnnouncer
    {
        public readonly List<(Guid User, Guid Trip)> Sent = [];

        public Task AnnounceWatchEndAsync(Guid userId, Guid tripId)
        {
            Sent.Add((userId, tripId));
            return fail ? throw new InvalidOperationException("redis") : Task.CompletedTask;
        }
    }

    private static async Task<(HubConnectionRegistry Registry, Groups Groups, LocalWatchEnder Ender, Guid User, Guid Other)> Setup(params string[] throwFor)
    {
        var registry = new HubConnectionRegistry();
        var groups = new Groups(throwFor);
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        foreach (var (conn, who) in new[] { ("m1", user), ("m2", user), ("m3", user), ("o1", other) })
        {
            registry.AddOrEvict(who, new HubCaller(conn, HubKit.Seeker(who)));
            await groups.AddToGroupAsync(conn, OutingLive.WatchGroup(Trip));
            await groups.AddToGroupAsync(conn, OutingLive.WatchGroup(OtherTrip));
        }
        return (registry, groups, new LocalWatchEnder(registry, new Hub(groups), NullLogger<LocalWatchEnder>.Instance), user, other);
    }

    private static RedisHubRevokeBus Bus(HubConnectionRegistry registry, IHubContext<ChatHub> hub, LocalWatchEnder? watch)
        => new("localhost:1", "t", new LocalSessionEnder(registry, hub, NullLogger<LocalSessionEnder>.Instance), NullLogger<RedisHubRevokeBus>.Instance, watch);

    [Fact]
    public async Task The_local_sockets_end_first_and_the_end_is_announced_to_the_other_instances()
    {
        var (registry, groups, ender, user, other) = await Setup();
        var announcer = new Announcer();

        await new OutingWatch(ender, NullLogger<OutingWatch>.Instance, announcer).EndAsync(user, Trip);

        Assert.Equal([(user, Trip)], announcer.Sent);
        foreach (var c in new[] { "m1", "m2", "m3" }) Assert.DoesNotContain(OutingLive.WatchGroup(Trip), groups.Log.Of(c));
        Assert.Contains(OutingLive.WatchGroup(Trip), groups.Log.Of("o1"));
        Assert.Contains(OutingLive.WatchGroup(OtherTrip), groups.Log.Of("m1"));
    }

    [Fact]
    public async Task A_failing_announcement_never_throws_and_the_local_end_already_happened()
    {
        var (_, groups, ender, user, _) = await Setup();

        await new OutingWatch(ender, NullLogger<OutingWatch>.Instance, new Announcer(fail: true)).EndAsync(user, Trip);

        Assert.DoesNotContain(OutingLive.WatchGroup(Trip), groups.Log.Of("m1"));
    }

    [Fact]
    public async Task Without_a_backplane_the_end_stays_local()
    {
        var (_, groups, ender, user, _) = await Setup();

        await new OutingWatch(ender, NullLogger<OutingWatch>.Instance).EndAsync(user, Trip);

        Assert.DoesNotContain(OutingLive.WatchGroup(Trip), groups.Log.Of("m2"));
    }

    [Fact]
    public async Task A_group_removal_that_throws_does_not_stop_the_other_sockets()
    {
        var (_, groups, ender, user, _) = await Setup("m1");

        await ender.EndAsync(user, Trip);

        Assert.Contains(OutingLive.WatchGroup(Trip), groups.Log.Of("m1"));
        Assert.DoesNotContain(OutingLive.WatchGroup(Trip), groups.Log.Of("m2"));
        Assert.DoesNotContain(OutingLive.WatchGroup(Trip), groups.Log.Of("m3"));
    }

    [Fact]
    public async Task A_message_from_another_instance_ends_only_that_users_watch_of_that_trip_here()
    {
        var (registry, groups, ender, user, _) = await Setup();
        var bus = Bus(registry, new Hub(groups), ender);

        await bus.OnWatchMessageAsync(RedisHubRevokeBus.EncodeWatch(user, Guid.NewGuid().ToString("N"), Trip));

        foreach (var c in new[] { "m1", "m2", "m3" })
        {
            Assert.DoesNotContain(OutingLive.WatchGroup(Trip), groups.Log.Of(c));
            Assert.Contains(OutingLive.WatchGroup(OtherTrip), groups.Log.Of(c));
        }
        Assert.Contains(OutingLive.WatchGroup(Trip), groups.Log.Of("o1"));
    }

    [Fact]
    public async Task Our_own_echo_is_ignored()
    {
        var (registry, groups, ender, user, _) = await Setup();
        var bus = Bus(registry, new Hub(groups), ender);

        await bus.OnWatchMessageAsync(RedisHubRevokeBus.EncodeWatch(user, bus.Origin, Trip));

        Assert.Contains(OutingLive.WatchGroup(Trip), groups.Log.Of("m1"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("junk")]
    [InlineData("0123456789abcdef0123456789abcdef|0123456789abcdef0123456789abcdef")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz|0123456789abcdef0123456789abcdef|0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef|0123456789abcdef0123456789abcdef|0123456789abcdef0123456789abcdeX")]
    [InlineData("0123456789abcdef0123456789abcdef|0123456789abcdef0123456789abcdef|0123456789abcdef0123456789abcdef|extra")]
    public async Task A_malformed_message_is_ignored_and_changes_nothing(string? message)
    {
        var (registry, groups, ender, _, _) = await Setup();
        var bus = Bus(registry, new Hub(groups), ender);

        await bus.OnWatchMessageAsync(message);

        Assert.Equal(8, groups.Log.Added.Count);
        Assert.Empty(groups.Log.Removed);
        Assert.False(RedisHubRevokeBus.TryDecodeWatch(message, out _, out _, out _));
    }

    [Fact]
    public async Task A_throwing_local_end_in_the_message_handler_never_escapes()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        registry.AddOrEvict(user, new HubCaller("m1", HubKit.Seeker(user)));
        var ender = new LocalWatchEnder(registry, new Hub(new Groups("m1")), NullLogger<LocalWatchEnder>.Instance);
        var bus = Bus(registry, new Hub(new Groups()), ender);

        await bus.OnWatchMessageAsync(RedisHubRevokeBus.EncodeWatch(user, Guid.NewGuid().ToString("N"), Trip));
    }

    [Fact]
    public async Task The_announcement_goes_on_its_own_channel_transport_and_a_missing_connection_does_not_throw()
    {
        var (registry, groups, ender, user, _) = await Setup();
        var bus = Bus(registry, new Hub(groups), ender);
        var sent = new List<string>();
        var revokeSent = 0;
        bus.Transport = _ => { revokeSent++; return Task.FromResult(true); };
        bus.WatchTransport = m => { sent.Add(m); return Task.FromResult(true); };

        await bus.AnnounceWatchEndAsync(user, Trip);
        bus.WatchTransport = _ => Task.FromResult(false);
        await bus.AnnounceWatchEndAsync(user, Trip);
        bus.WatchTransport = _ => throw new TimeoutException();
        await bus.AnnounceWatchEndAsync(user, Trip);

        Assert.Equal(0, revokeSent);
        Assert.Single(sent);
        Assert.True(RedisHubRevokeBus.TryDecodeWatch(sent[0], out var decodedUser, out var origin, out var decodedTrip));
        Assert.Equal((user, bus.Origin, Trip), (decodedUser, origin, decodedTrip));
    }

    // ---- admin sweep ----

    private sealed class UserSessions : ISessionCache
    {
        public readonly List<Guid> Asked = [];
        public Task<Guid?> GetAsync(Guid sessionId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlySet<Guid>?> InactiveAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct = default)
        {
            Asked.AddRange(sessionIds);
            return Task.FromResult<IReadOnlySet<Guid>?>(new HashSet<Guid>());
        }

        public Task RemoveAsync(Guid sessionId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveUserAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class AdminStore(Func<IReadOnlyCollection<Guid>, IReadOnlySet<Guid>> inactive) : IAdminSessionLiveness
    {
        public readonly List<List<Guid>> Calls = [];

        public Task<IReadOnlySet<Guid>> InactiveAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct = default)
        {
            Calls.Add(sessionIds.ToList());
            return Task.FromResult(inactive(sessionIds));
        }
    }

    private static ClaimsPrincipal Admin(Guid admin, Guid session) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, admin.ToString()), new Claim("session_id", session.ToString()), new Claim("actor_type", "admin")], "test"));

    private static (HubSessionSweeper Sweeper, HubConnectionRegistry Registry, UserSessions Users, HubCaller Dead, HubCaller Live, HubCaller User, Guid DeadSession, Guid LiveSession)
        Build(IAdminSessionLiveness? admin, Func<Guid, bool>? isDead = null)
    {
        var registry = new HubConnectionRegistry();
        Guid deadAdmin = Guid.NewGuid(), liveAdmin = Guid.NewGuid(), user = Guid.NewGuid();
        Guid deadSession = Guid.NewGuid(), liveSession = Guid.NewGuid();
        var dead = new HubCaller("a-dead", Admin(deadAdmin, deadSession));
        var live = new HubCaller("a-live", Admin(liveAdmin, liveSession));
        var plain = new HubCaller("u1", HubKit.Seeker(user));
        registry.AddOrEvict(deadAdmin, dead);
        registry.AddOrEvict(liveAdmin, live);
        registry.AddOrEvict(user, plain);
        var users = new UserSessions();
        var services = new ServiceCollection().AddSingleton<ISessionCache>(users);
        if (admin is not null) services.AddSingleton(admin);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var sweeper = new HubSessionSweeper(registry, scopes, new LocalSessionEnder(registry, new HubSendLog(), NullLogger<LocalSessionEnder>.Instance), NullLogger<HubSessionSweeper>.Instance);
        return (sweeper, registry, users, dead, live, plain, deadSession, liveSession);
    }

    [Fact]
    public async Task A_db_revoked_admin_session_closes_its_sockets_after_two_sweeps_and_nothing_else_closes()
    {
        var holder = new Guid[1];
        var store = new AdminStore(ids => ids.Where(id => id == holder[0]).ToHashSet());
        var (sweeper, _, users, dead, live, plain, deadSession, liveSession) = Build(store);
        holder[0] = deadSession;

        Assert.Empty(await sweeper.SweepOnceAsync(default));
        Assert.False(dead.Aborted);
        var ended = await sweeper.SweepOnceAsync(default);

        Assert.Single(ended);
        Assert.True(dead.Aborted);
        Assert.False(live.Aborted);
        Assert.False(plain.Aborted);
        Assert.All(store.Calls, call => Assert.Equal(2, call.Count));
        Assert.Contains(liveSession, store.Calls[0]);
        Assert.DoesNotContain(deadSession, users.Asked);
        Assert.DoesNotContain(liveSession, users.Asked);
    }

    [Fact]
    public async Task A_failed_admin_lookup_closes_nothing_and_a_session_back_alive_is_forgotten()
    {
        var mode = "dead";
        Guid deadSession = Guid.Empty;
        var store = new AdminStore(ids => mode switch
        {
            "throw" => throw new InvalidOperationException("db"),
            "dead" => ids.Where(id => id == deadSession).ToHashSet(),
            _ => new HashSet<Guid>(),
        });
        var (sweeper, _, _, dead, _, _, session, _) = Build(store);
        deadSession = session;

        await sweeper.SweepOnceAsync(default);
        mode = "throw";
        Assert.Empty(await sweeper.SweepOnceAsync(default));
        Assert.False(dead.Aborted);
        mode = "alive";
        Assert.Empty(await sweeper.SweepOnceAsync(default));
        mode = "dead";
        Assert.Empty(await sweeper.SweepOnceAsync(default));

        Assert.False(dead.Aborted);
    }

    [Fact]
    public async Task Without_an_admin_store_the_admin_sockets_are_left_alone()
    {
        var (sweeper, _, _, dead, _, _, _, _) = Build(null);

        await sweeper.SweepOnceAsync(default);
        await sweeper.SweepOnceAsync(default);

        Assert.False(dead.Aborted);
    }
}
