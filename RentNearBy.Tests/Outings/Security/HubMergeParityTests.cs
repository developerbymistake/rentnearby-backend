using Microsoft.Extensions.Configuration;
using System.Reflection;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Tests.Outings.Edge;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Security;

// R-M2: ONE socket per user. Every banner, notification and chat event keeps its name and its group and arrives on
// the ChatHub connection; the two old socket paths are gone.
public class HubMergeParityTests
{
    private static string OldPath(string hub) => "/hubs/" + hub;

    [Fact]
    public async Task Banner_and_notification_senders_reach_the_chat_socket_with_the_same_event_and_group()
    {
        var chat = new HubSendLog();
        IHubContext<BannerHub> banner = new MergedHubContext<BannerHub>(chat);
        IHubContext<NotificationHub> notification = new MergedHubContext<NotificationHub>(chat);
        var user = Guid.NewGuid();
        var district = Guid.NewGuid();
        var request = Guid.NewGuid();

        await banner.Clients.Group($"district_{district}").SendAsync("BannerActivated", new { id = 1 }, TestContext.Current.CancellationToken);
        await banner.Clients.Group($"district_{district}").SendAsync("BannerDeactivated", new { id = 1 }, TestContext.Current.CancellationToken);
        await notification.Clients.Group($"user_{user}").SendAsync("NotificationReceived", new { id = 2 }, TestContext.Current.CancellationToken);
        await notification.Clients.Group(TaxiRequestRoutes.HubGroup(request)).SendAsync(TaxiRequestRoutes.HubEvent, new { v = 1 }, TestContext.Current.CancellationToken);
        await notification.Clients.Groups([$"user_{user}"]).SendAsync(OutingLive.Event, new { tripId = (Guid?)null, scope = OutingLive.Friends }, TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                (HubGroups.District(district), "BannerActivated"), (HubGroups.District(district), "BannerDeactivated"),
                (HubGroups.User(user), "NotificationReceived"), (TaxiRequestRoutes.HubGroup(request), TaxiRequestRoutes.HubEvent),
                (HubGroups.User(user), OutingLive.Event),
            ],
            chat.Log.Sent.Select(s => (s.Target, s.Event)).ToList());
        Assert.Same(chat.Groups, banner.Groups);
        Assert.Same(chat.Groups, notification.Groups);
    }

    [Fact]
    public void The_container_hands_out_the_merged_contexts()
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = "Host=localhost;Database=test;Username=test;Password=test",
            ["Jwt:Key"] = "unit-test-signing-key-unit-test-signing-key",
        });
        builder.Services.AddApplicationServices(builder.Configuration);
        using var app = builder.Build();

        Assert.IsType<MergedHubContext<BannerHub>>(app.Services.GetRequiredService<IHubContext<BannerHub>>());
        Assert.IsType<MergedHubContext<NotificationHub>>(app.Services.GetRequiredService<IHubContext<NotificationHub>>());
        Assert.IsNotType<MergedHubContext<ChatHub>>(app.Services.GetRequiredService<IHubContext<ChatHub>>());
        Assert.Same(app.Services.GetRequiredService<IHubContext<ChatHub>>().Clients, app.Services.GetRequiredService<IHubContext<NotificationHub>>().Clients);
    }

    [Fact]
    public void The_chat_hub_carries_the_methods_of_the_two_old_sockets_and_the_outing_watch()
    {
        var methods = typeof(ChatHub).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName).Select(m => m.Name).ToHashSet();

        foreach (var name in new[]
                 {
                     "DmSend", "DmRead", "JoinConversation", "LeaveConversation",
                     nameof(NotificationHub.SubscribeTaxiRequest), nameof(NotificationHub.UnsubscribeTaxiRequest),
                     OutingLive.JoinDistrictMethod, OutingLive.WatchMethod, OutingLive.UnwatchMethod,
                 })
            Assert.Contains(name, methods);
    }

    [Fact]
    public async Task A_district_is_joined_by_the_hub_method_and_one_connection_holds_one_district()
    {
        var groups = new HubGroupLog();
        var caller = new HubCaller("c1", HubKit.Seeker(Guid.NewGuid()));
        var hub = HubKit.Hub(caller, groups);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();

        await hub.JoinDistrict(first.ToString());
        await hub.JoinDistrict(first.ToString());
        Assert.Equal([$"district_{first}"], groups.Of("c1"));

        await hub.JoinDistrict(second.ToString());
        Assert.Equal([$"district_{second}"], groups.Of("c1"));

        await hub.JoinDistrict("not-a-guid");
        await hub.JoinDistrict("x'); DROP");
        Assert.Equal([$"district_{second}"], groups.Of("c1"));
    }

    [Fact]
    public async Task Connecting_joins_the_user_group_and_only_a_seeker_joins_the_dm_group()
    {
        var seeker = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var groups = new HubGroupLog();

        await HubKit.Hub(new HubCaller("s", HubKit.Seeker(seeker)), groups).OnConnectedAsync();
        await HubKit.Hub(new HubCaller("o", HubKit.Caller(owner, UserRoles.StayOwner)), groups).OnConnectedAsync();

        Assert.Equal([$"user_{seeker}", SocialHubEventNames.Group(seeker)], groups.Of("s"));
        Assert.Equal([$"user_{owner}"], groups.Of("o"));
    }

    [Fact]
    public void Group_names_did_not_move()
    {
        var id = Guid.Parse("11111111-1111-4111-8111-111111111111");
        Assert.Equal("user_11111111-1111-4111-8111-111111111111", HubGroups.User(id));
        Assert.Equal("district_11111111-1111-4111-8111-111111111111", HubGroups.District(id));
        Assert.Equal("outing_11111111-1111-4111-8111-111111111111", OutingLive.WatchGroup(id));
        Assert.Equal("PlanChanged", OutingLive.Event);
    }

    [Fact]
    public void Existing_senders_still_name_their_events_and_groups()
    {
        var api = string.Join('\n', OutingModel.Sources("RentNearBy.Api").Select(s => s.Text));
        foreach (var name in new[] { "BannerActivated", "BannerDeactivated", "NotificationReceived", "ConversationStatusChanged", "UnreadCountChanged", "MessagesRead" })
            Assert.Contains($"SendAsync(\"{name}\"", api);
        Assert.Contains("SendAsync(TaxiRequestRoutes.HubEvent", api);
        Assert.Contains("Group($\"district_{banner.DistrictId}\")", api);
    }

    [Fact]
    public void The_banner_socket_no_longer_reads_a_district_from_the_query_string()
    {
        var banner = EdgeSources.Read("RentNearBy.Api", "Hubs", "BannerHub.cs");
        Assert.DoesNotContain("Request.Query", banner);
        Assert.DoesNotContain("Request.Query[\"districtId\"]", EdgeSources.Read("RentNearBy.Api", "Hubs", "ChatHub.cs"));
    }

    // Closed by the integration lane (the route map is its file): only the chat socket path is mapped.
    [Fact]
    public void Only_the_chat_socket_path_is_mapped()
    {
        var api = string.Join('\n', OutingModel.Sources("RentNearBy.Api").Select(s => s.Text));
        Assert.Contains($"MapHub<ChatHub>(\"{OldPath("chat")}\", EdgeExtensions.ConfigureHubEndpoint)", api);
        Assert.DoesNotContain($"\"{OldPath("banner")}\"", api);
        Assert.DoesNotContain($"\"{OldPath("notification")}\"", api);
    }

    [Fact]
    public void SignalR_is_configured_once_with_the_edge_numbers()
    {
        var options = new HubOptions();
        EdgeExtensions.ConfigureHub(options);

        Assert.Equal(8 * 1024, options.MaximumReceiveMessageSize);
        Assert.Equal(TimeSpan.FromSeconds(20), options.KeepAliveInterval);
        Assert.Equal(TimeSpan.FromSeconds(60), options.ClientTimeoutInterval);
        Assert.Equal(TimeSpan.FromSeconds(10), options.HandshakeTimeout);
        Assert.Equal(40_000, EdgeExtensions.MaxUpgradedConnections);
        Assert.Contains("MaxConcurrentUpgradedConnections = EdgeExtensions.MaxUpgradedConnections", EdgeSources.Read("RentNearBy.Api", "Program.cs"));
        Assert.Equal([5000, 5001], EdgePorts.Read(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [EdgePorts.ConfigKey] = "5000, 5001" }).Build()));
    }
}

// R-S23: at most 5 sockets per user; the oldest is ended.
public class HubConnectionCapTests
{
    [Fact]
    public void The_sixth_connection_pushes_the_oldest_out()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var callers = Enumerable.Range(1, 6).Select(i => new HubCaller("c" + i, HubKit.Seeker(user))).ToList();

        for (var i = 0; i < 5; i++) Assert.Empty(registry.AddOrEvict(user, callers[i]));
        var evicted = registry.AddOrEvict(user, callers[5]);

        Assert.Equal(["c1"], evicted.Select(c => c.ConnectionId));
        Assert.Equal(["c2", "c3", "c4", "c5", "c6"], registry.Of(user).Select(c => c.ConnectionId));
        Assert.Equal(5, registry.Count);
        Assert.Equal(5, HubConnectionRegistry.MaxPerUser);
    }

    [Fact]
    public async Task The_hub_aborts_the_connection_that_fell_out()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var groups = new HubGroupLog();
        var callers = Enumerable.Range(1, 6).Select(i => new HubCaller("c" + i, HubKit.Seeker(user))).ToList();

        foreach (var caller in callers) await HubKit.Hub(caller, groups, registry).OnConnectedAsync();

        Assert.True(callers[0].Aborted);
        Assert.All(callers.Skip(1), c => Assert.False(c.Aborted));
    }

    [Fact]
    public async Task The_evicted_client_is_told_before_it_is_aborted()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var groups = new HubGroupLog();
        var clients = new RecordingCallerClients();
        var callers = Enumerable.Range(1, 6).Select(i => new HubCaller("c" + i, HubKit.Seeker(user))).ToList();

        foreach (var caller in callers) await HubKit.Hub(caller, groups, registry, clients).OnConnectedAsync();

        Assert.Equal([("c1", HubConnectionRegistry.EvictedEvent)], clients.Sent);
        Assert.True(callers[0].Aborted);
    }

    [Fact]
    public async Task A_disconnect_frees_its_place_and_another_user_is_not_counted()
    {
        var registry = new HubConnectionRegistry();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var groups = new HubGroupLog();
        var first = new HubCaller("a1", HubKit.Seeker(a));
        await HubKit.Hub(first, groups, registry).OnConnectedAsync();
        await HubKit.Hub(new HubCaller("b1", HubKit.Seeker(b)), groups, registry).OnConnectedAsync();
        Assert.Equal(2, registry.Count);

        await HubKit.Hub(first, groups, registry).OnDisconnectedAsync(null);

        Assert.Empty(registry.Of(a));
        Assert.Single(registry.Of(b));
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public void The_same_connection_added_twice_is_counted_once()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var caller = new HubCaller("c1", HubKit.Seeker(user));
        registry.AddOrEvict(user, caller);
        registry.AddOrEvict(user, caller);
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public async Task Parallel_connects_of_one_user_never_leave_more_than_five()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var callers = Enumerable.Range(1, 200).Select(i => new HubCaller("c" + i, HubKit.Seeker(user))).ToList();

        await Task.WhenAll(callers.Select(c => Task.Run(() =>
        {
            foreach (var gone in registry.AddOrEvict(user, c)) gone.Abort();
        }, TestContext.Current.CancellationToken)));

        Assert.Equal(5, registry.Of(user).Count);
        Assert.Equal(5, registry.Count);
        Assert.Equal(195, callers.Count(c => c.Aborted));
    }
}
