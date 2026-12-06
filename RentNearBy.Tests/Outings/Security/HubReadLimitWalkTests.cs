using System.Reflection;
using Microsoft.AspNetCore.SignalR;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Buddy;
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

        // A send asks its clientMessageId marker first (one permit per user and id); when that is spent it reads as a replay
        // and asks the user's small replay bucket, then stops: the send limit and the statement are never reached.
        if (methodName == nameof(ChatHub.DmSend))
        {
            Assert.Equal(2, limiter.Asked.Count);
            Assert.StartsWith($"social:chatcid:{Me}:", limiter.Asked[0]);
            Assert.Equal(OutingRateLimits.ChatReplay(Me).Key, limiter.Asked[1]);
        }
        else
            Assert.EndsWith(Me.ToString(), Assert.Single(limiter.Asked));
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

    // Allows the first N permits per key, remembers nothing else.
    private sealed class CountingLimiter(Dictionary<string, int> max) : IRateLimitService
    {
        private readonly Dictionary<string, int> _used = [];

        public Task<RateLimitResult> CheckAsync(string key, int maxAttempts, TimeSpan window, int permits = 1)
        {
            var used = _used.GetValueOrDefault(key);
            if (used + permits > maxAttempts) return Task.FromResult(new RateLimitResult(false, 0, TimeSpan.FromSeconds(12)));
            _used[key] = used + permits;
            return Task.FromResult(new RateLimitResult(true, maxAttempts - used - permits, null, "t"));
        }

        public Task ReleaseAsync(string key, string token) => Task.CompletedTask;
    }

    private sealed class SeqChat : ISocialChatService
    {
        public List<(Guid Room, long Seq)> Stored { get; } = [];

        public Task<BuddyResult<ChatMessageDto>> SendAsync(Guid me, Guid roomId, Guid clientMessageId, string text, CancellationToken ct = default)
            => throw new InvalidOperationException();

        public Task<BuddyResult<ChatUnreadDto>> ReadAsync(Guid me, Guid roomId, long seq, CancellationToken ct = default)
        {
            Stored.Add((roomId, seq));
            return Task.FromResult(BuddyResult<ChatUnreadDto>.Success(new ChatUnreadDto()));
        }
    }

    // B7: 70 read marks of one room in a minute. The stored marks are the allowed calls; every other call answers
    // throttled + retryAfterMs (never void), so the client knows to resend its highest seq.
    [Fact]
    public async Task Seventy_reads_in_a_minute_store_the_allowed_ones_and_the_rest_answer_throttled_with_a_wait()
    {
        var chat = new SeqChat();
        var limiter = new CountingLimiter([]);
        var hub = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(Me)), new HubGroupLog());
        var room = Guid.NewGuid().ToString();

        var answers = new List<DmReadResultDto>();
        for (var seq = 1; seq <= 70; seq++) answers.Add(await hub.DmRead(room, seq, chat, limiter));

        Assert.Equal(OutingRateLimits.DmReadsPerRoomPerMinute, answers.Count(a => a.Ok));
        Assert.Equal(OutingRateLimits.DmReadsPerRoomPerMinute, chat.Stored.Max(x => x.Seq));
        var throttled = answers.Where(a => a.Throttled).ToList();
        Assert.Equal(70 - OutingRateLimits.DmReadsPerRoomPerMinute, throttled.Count);
        Assert.All(throttled, a => { Assert.False(a.Ok); Assert.True(a.RetryAfterMs >= 250); });
        Assert.Equal(70, answers.Last().Seq);
    }

    [Fact]
    public async Task A_busy_room_cannot_spend_the_read_budget_of_another_room()
    {
        var chat = new SeqChat();
        var limiter = new CountingLimiter([]);
        var hub = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(Me)), new HubGroupLog());
        var busy = Guid.NewGuid().ToString();
        var quiet = Guid.NewGuid().ToString();

        for (var seq = 1; seq <= 60; seq++) await hub.DmRead(busy, seq, chat, limiter);
        var other = await hub.DmRead(quiet, 9, chat, limiter);

        Assert.True(other.Ok);
        Assert.False(other.Throttled);
        Assert.Contains((Guid.Parse(quiet), 9L), chat.Stored);
    }

    [Fact]
    public async Task The_user_wide_budget_caps_many_rooms_together()
    {
        var chat = new SeqChat();
        var limiter = new CountingLimiter([]);
        var hub = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(Me)), new HubGroupLog());

        var results = new List<DmReadResultDto>();
        for (var i = 0; i < OutingRateLimits.DmReadsPerUserPerMinute + 5; i++)
            results.Add(await hub.DmRead(Guid.NewGuid().ToString(), 1, chat, limiter));

        Assert.Equal(OutingRateLimits.DmReadsPerUserPerMinute, results.Count(r => r.Ok));
        Assert.Equal(5, results.Count(r => r.Throttled));
    }

    [Fact]
    public async Task A_bad_room_id_answers_not_ok_instead_of_returning_nothing()
    {
        var hub = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(Me)), new HubGroupLog());
        var answer = await hub.DmRead("nope", 3, new SeqChat(), new CountingLimiter([]));
        Assert.False(answer.Ok);
        Assert.False(answer.Throttled);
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
