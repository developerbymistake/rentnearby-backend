using System.Reflection;
using Microsoft.AspNetCore.SignalR;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Tests.Outings.Security;

// SEC2-4: one token, five sockets, a loop of hub calls with random ids. EVERY hub method that is handed a service (the
// only way a hub method reaches the database) asks a per-user limit first and does no work once it is spent. The walk
// is by reflection over every Hub of the API, so a new method cannot skip the limit.
public class HubReadLimitWalkTests
{
    private static readonly Guid Me = Guid.Parse("55555555-5555-4555-8555-555555555555");

    // Denies every key and records what was asked.
    private sealed class SpentLimiter : IRateLimitService
    {
        public List<string> Asked { get; } = [];

        public Task<RateLimitResult> CheckAsync(string key, int maxAttempts, TimeSpan window, int permits = 1)
        {
            Asked.Add(key);
            return Task.FromResult(new RateLimitResult(false, 0, TimeSpan.FromSeconds(9)));
        }

        public Task ReleaseAsync(string key, string token) => Task.CompletedTask;
    }

    // Any call on a service behind a spent limit fails the walk.
    public class Untouchable : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new InvalidOperationException($"{targetMethod?.DeclaringType?.Name}.{targetMethod?.Name} was reached behind a spent limit.");
    }

    private static readonly Dictionary<Type, Func<HubCaller, IGroupManager, Hub>> Makers = new()
    {
        [typeof(ChatHub)] = (caller, groups) => HubKit.Hub(caller, groups),
        [typeof(NotificationHub)] = (caller, groups) => new NotificationHub { Context = caller, Groups = groups },
        [typeof(BannerHub)] = (caller, groups) => new BannerHub { Context = caller, Groups = groups },
    };

    private static bool IsWire(Type t) => t == typeof(string) || t.IsPrimitive || t == typeof(Guid) || t == typeof(decimal);

    private static bool IsService(ParameterInfo p) => !IsWire(p.ParameterType) && p.ParameterType != typeof(IRateLimitService);

    private static IEnumerable<Type> Hubs()
        => typeof(ChatHub).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(Hub).IsAssignableFrom(t));

    private static IEnumerable<MethodInfo> Methods(Type hub)
        => hub.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName && !m.IsVirtual);

    private static List<(string Hub, string Method)> Found()
        => Hubs().SelectMany(hub => Methods(hub).Where(m => m.GetParameters().Any(IsService)).Select(m => (hub.Name, m.Name))).ToList();

    public static TheoryData<string, string> ServiceMethods()
    {
        var data = new TheoryData<string, string>();
        foreach (var (hub, method) in Found()) data.Add(hub, method);
        return data;
    }

    private static object? Argument(ParameterInfo p, IRateLimitService limiter)
    {
        var type = p.ParameterType;
        if (type == typeof(IRateLimitService)) return limiter;
        if (type == typeof(string)) return Guid.NewGuid().ToString();
        if (IsWire(type)) return Convert.ChangeType(1, type);
        // A class (the database context) is handed as null: touching it behind a spent limit throws and fails the walk.
        return type.IsInterface
            ? typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), 2, Type.EmptyTypes)!.MakeGenericMethod(type, typeof(Untouchable)).Invoke(null, null)
            : null;
    }

    [Fact]
    public void The_walk_knows_every_hub_and_finds_the_methods_of_the_finding()
    {
        Assert.Equal(Hubs().OrderBy(t => t.Name), Makers.Keys.OrderBy(t => t.Name));
        var found = Found().Select(f => $"{f.Hub}.{f.Method}").ToList();
        foreach (var name in new[] { "ChatHub.DmSend", "ChatHub.DmRead", "ChatHub.JoinConversation", "ChatHub.WatchOuting", "ChatHub.SubscribeTaxiRequest", "NotificationHub.SubscribeTaxiRequest" })
            Assert.Contains(name, found);
    }

    [Theory]
    [MemberData(nameof(ServiceMethods))]
    public async Task A_hub_method_that_is_handed_a_service_asks_a_per_user_limit_first_and_stops_when_it_is_spent(string hubName, string methodName)
    {
        var type = Hubs().Single(t => t.Name == hubName);
        var method = Methods(type).Single(m => m.Name == methodName);
        Assert.Contains(method.GetParameters(), p => p.ParameterType == typeof(IRateLimitService));
        var groups = new HubGroupLog();
        var limiter = new SpentLimiter();
        var hub = Makers[type](new HubCaller("c1", HubKit.Seeker(Me)), groups);

        var call = (Task)method.Invoke(hub, method.GetParameters().Select(p => Argument(p, limiter)).ToArray())!;
        await call;

        var key = Assert.Single(limiter.Asked);
        Assert.EndsWith(Me.ToString(), key);
        Assert.Empty(groups.Added);
    }

    // The joins that only read share ONE budget with WatchOuting: five sockets and three method names spend the same 60.
    [Theory]
    [InlineData(typeof(ChatHub), nameof(ChatHub.WatchOuting))]
    [InlineData(typeof(ChatHub), nameof(ChatHub.JoinConversation))]
    [InlineData(typeof(ChatHub), nameof(ChatHub.SubscribeTaxiRequest))]
    [InlineData(typeof(NotificationHub), nameof(NotificationHub.SubscribeTaxiRequest))]
    public async Task The_read_only_joins_spend_the_watch_budget_of_the_user(Type type, string methodName)
    {
        var method = Methods(type).Single(m => m.Name == methodName);
        var limiter = new SpentLimiter();
        var hub = Makers[type](new HubCaller("c1", HubKit.Seeker(Me)), new HubGroupLog());

        await (Task)method.Invoke(hub, method.GetParameters().Select(p => Argument(p, limiter)).ToArray())!;

        Assert.Equal([OutingRateLimits.WatchOuting(Me).Key], limiter.Asked);
    }

    [Fact]
    public void The_event_and_method_names_of_the_socket_did_not_move()
    {
        Assert.Equal("SubscribeTaxiRequest", TaxiRequestRoutes.HubSubscribe);
        Assert.Equal(nameof(ChatHub.SubscribeTaxiRequest), TaxiRequestRoutes.HubSubscribe);
        Assert.Equal("JoinConversation", nameof(ChatHub.JoinConversation));
        Assert.Equal(nameof(ChatHub.WatchOuting), OutingLive.WatchMethod);
    }
}
