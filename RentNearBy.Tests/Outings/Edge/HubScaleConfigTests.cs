using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Outings.Security;

namespace RentNearBy.Tests.Outings.Edge;

public class HubScaleConfigTests
{
    private static ServiceCollection Edge(string? redis)
    {
        var settings = new Dictionary<string, string?>();
        if (redis is not null) settings[EdgeExtensions.BackplaneConnectionKey] = redis;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        EdgeExtensions.AddEdge(services, config);
        return services;
    }

    private static bool HasRedisLifetime(IServiceCollection s)
        => s.Any(d => d.ServiceType == typeof(HubLifetimeManager<>) && d.ImplementationType?.Name.Contains("Redis") == true);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_backplane_config_keeps_the_in_memory_hub(string? value)
    {
        var services = Edge(value);

        Assert.False(HasRedisLifetime(services));
        Assert.Contains(services, d => d.ServiceType == typeof(IHubRevokeBus) && d.ImplementationType == typeof(LocalHubRevokeBus));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(RedisHubRevokeBus));
    }

    [Fact]
    public void A_redis_connection_registers_the_backplane_and_the_redis_revoke_bus()
    {
        var services = Edge("localhost:6379");

        Assert.True(HasRedisLifetime(services));
        Assert.Contains(services, d => d.ServiceType == typeof(RedisHubRevokeBus));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IHubRevokeBus) && d.ImplementationType == typeof(LocalHubRevokeBus));
    }

    [Fact]
    public void Hub_options_carry_the_reconnect_buffer_and_the_endpoint_closes_with_the_token()
    {
        var options = new HubOptions();
        EdgeExtensions.ConfigureHub(options);
        var endpoint = new Microsoft.AspNetCore.Http.Connections.HttpConnectionDispatcherOptions();
        EdgeExtensions.ConfigureHubEndpoint(endpoint);

        Assert.Equal(EdgeExtensions.HubStatefulReconnectBytes, options.StatefulReconnectBufferSize);
        Assert.True(endpoint.CloseOnAuthenticationExpiration);
    }

    [Theory]
    [InlineData("/hubs/chat", "tok")]
    [InlineData("/Hubs/chat", "tok")]
    [InlineData("/api/v1/trips", null)]
    [InlineData("/api/v1/hubs/chat", null)]
    [InlineData("/hubsx/chat", null)]
    public void The_query_token_is_read_only_on_the_hub_path(string path, string? expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.QueryString = new QueryString("?access_token=tok");

        Assert.Equal(expected, AuthenticationExtensions.ReadHubQueryToken(context.Request));
    }

    [Fact]
    public void The_registry_evicts_the_least_recently_active_socket_and_never_holds_more_than_five()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var callers = Enumerable.Range(1, 7).Select(i => new HubCaller("c" + i, HubKit.Seeker(user))).ToList();

        for (var i = 0; i < 5; i++) Assert.Empty(registry.AddOrEvict(user, callers[i]));
        registry.Touch(user, "c1"); // the oldest connection is the most active one now
        var evicted = registry.AddOrEvict(user, callers[5]);

        Assert.Equal(["c2"], evicted.Select(c => c.ConnectionId));
        registry.Touch(user, "c3");
        Assert.Equal(["c4"], registry.AddOrEvict(user, callers[6]).Select(c => c.ConnectionId));
        Assert.Equal(HubConnectionRegistry.MaxPerUser, registry.Of(user).Count);
        Assert.Equal(HubConnectionRegistry.MaxPerUser, registry.Count);
    }

    [Fact]
    public void A_new_connection_is_never_the_one_evicted()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var callers = Enumerable.Range(1, 6).Select(i => new HubCaller("c" + i, HubKit.Seeker(user))).ToList();

        for (var i = 0; i < 5; i++) registry.AddOrEvict(user, callers[i]);
        foreach (var id in new[] { "c1", "c2", "c3", "c4", "c5" }) registry.Touch(user, id);

        Assert.DoesNotContain("c6", registry.AddOrEvict(user, callers[5]).Select(c => c.ConnectionId));
    }

    [Fact]
    public async Task The_local_revoke_bus_ends_only_the_sockets_of_that_user()
    {
        var registry = new HubConnectionRegistry();
        var target = Guid.NewGuid();
        var other = Guid.NewGuid();
        var mine = new[] { new HubCaller("a1", HubKit.Seeker(target)), new HubCaller("a2", HubKit.Seeker(target)) };
        var theirs = new HubCaller("b1", HubKit.Seeker(other));
        foreach (var c in mine) registry.AddOrEvict(target, c);
        registry.AddOrEvict(other, theirs);
        var hub = new RecordingHub();
        IHubRevokeBus bus = new LocalHubRevokeBus(new LocalSessionEnder(registry, hub, NullLogger<LocalSessionEnder>.Instance));

        await bus.PublishAsync(target, "logout");

        Assert.All(mine, c => Assert.True(c.Aborted));
        Assert.False(theirs.Aborted);
        Assert.Equal(["a1", "a2"], hub.Sent.Select(s => s.Conn).Order());
        Assert.All(hub.Sent, s => Assert.Equal(SocialHubEventNames.SessionEnded, s.Method));
    }

    [Fact]
    public async Task The_session_revoker_delegates_to_the_bus_and_has_no_loop_of_its_own()
    {
        var bus = new RecordingBus();
        var id = Guid.NewGuid();

        await new HubSessionRevoker(bus).RevokeAsync(id, "logout");

        Assert.Equal([(id, "logout")], bus.Calls);
    }

    [Fact]
    public async Task The_redis_bus_ends_the_local_sockets_when_it_has_no_redis_yet()
    {
        var registry = new HubConnectionRegistry();
        var id = Guid.NewGuid();
        var socket = new HubCaller("a1", HubKit.Seeker(id));
        registry.AddOrEvict(id, socket);
        var ender = new LocalSessionEnder(registry, new RecordingHub(), NullLogger<LocalSessionEnder>.Instance);
        var bus = new RedisHubRevokeBus("localhost:1", "t", ender, NullLogger<RedisHubRevokeBus>.Instance);

        await bus.PublishAsync(id, "logout");

        Assert.True(socket.Aborted);
    }

    [Fact]
    public void The_chat_hub_is_mapped_with_the_endpoint_options()
    {
        var map = EdgeSources.Read("RentNearBy.Api", "Extensions", "ApiRouteMap.cs");
        Assert.Contains("MapHub<ChatHub>(\"/hubs/chat\", EdgeExtensions.ConfigureHubEndpoint)", map);
    }

    private sealed class RecordingBus : IHubRevokeBus
    {
        public List<(Guid, string)> Calls { get; } = [];
        public Task PublishAsync(Guid userId, string reason, CancellationToken ct = default)
        {
            Calls.Add((userId, reason));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void The_redis_revoke_message_round_trips_and_a_bad_one_is_refused()
    {
        var id = Guid.NewGuid();
        var origin = Guid.NewGuid().ToString("N");

        Assert.True(RedisHubRevokeBus.TryDecode(RedisHubRevokeBus.Encode(id, origin, "paused"), out var user, out var from, out var reason));
        Assert.Equal(id, user);
        Assert.Equal(origin, from);
        Assert.Equal("paused", reason);
        Assert.False(RedisHubRevokeBus.TryDecode("junk", out _, out _, out _));
        Assert.False(RedisHubRevokeBus.TryDecode(null, out _, out _, out _));
        Assert.False(RedisHubRevokeBus.TryDecode(id.ToString("N") + "|paused", out _, out _, out _));
    }

    [Fact]
    public async Task The_redis_bus_ends_local_sockets_once_on_publish_and_ignores_its_own_echo_but_obeys_another_instance()
    {
        var registry = new HubConnectionRegistry();
        var id = Guid.NewGuid();
        var socket = new HubCaller("a1", HubKit.Seeker(id));
        registry.AddOrEvict(id, socket);
        var hub = new RecordingHub();
        var bus = new RedisHubRevokeBus("localhost:1", "t", new LocalSessionEnder(registry, hub, NullLogger<LocalSessionEnder>.Instance), NullLogger<RedisHubRevokeBus>.Instance);

        await bus.PublishAsync(id, "logout");
        Assert.True(socket.Aborted);
        Assert.Single(hub.Sent);

        var origin = bus.Origin;
        await bus.OnMessageAsync(RedisHubRevokeBus.Encode(id, origin, "logout"));
        Assert.Single(hub.Sent);

        await bus.OnMessageAsync(RedisHubRevokeBus.Encode(id, Guid.NewGuid().ToString("N"), "logout"));
        Assert.Equal(2, hub.Sent.Count);
    }

    private sealed class RecordingHub : IHubContext<ChatHub>
    {
        public List<(string Conn, string Method)> Sent { get; } = [];
        public IHubClients Clients => new FakeClients(this);
        public IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class FakeClients(RecordingHub owner) : IHubClients
    {
        public IClientProxy Client(string connectionId) => new Proxy(owner, connectionId);
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class Proxy(RecordingHub owner, string conn) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            owner.Sent.Add((conn, method));
            return Task.CompletedTask;
        }
    }
}
