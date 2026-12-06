using System.Reflection;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Outings.Edge;

namespace RentNearBy.Tests.Outings.Security;

// R-S7 (hub part): the hub has NO gate of its own for a send or a read. Membership, lock, hidden, hold, outing state
// and the seeker role are predicates of the statement behind ISocialChatService (one place for REST and hub); the hub
// passes every refusal through unchanged and only adds the rate limits. The statement-level cases (locked, hidden,
// held sender, removed, left, completed) are the chat service's own tests.
public class HubGateCoverageTests
{
    private static readonly Guid Me = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly string Room = Guid.NewGuid().ToString();
    private static readonly string Client = Guid.NewGuid().ToString();

    private static ChatHub Hub(Guid? user = null, string? role = UserRoles.Seeker)
        => HubKit.Hub(new HubCaller("c1", HubKit.Caller(user ?? Me, role)), new HubGroupLog());

    public static TheoryData<string> Refusals =>
    [
        SocialErrorTypes.OutingReadOnly,      // locked outing, non-owner
        SocialErrorTypes.ItemLockedByPlan,    // locked outing, owner
        SocialErrorTypes.OutingHidden,        // hidden by an admin
        SocialErrorTypes.SocialOnHold,        // held sender
        SocialErrorTypes.RoomNotFound,        // removed or left member, stranger
        SocialErrorTypes.TripCompleted,       // completed outing after the chat window
        SocialErrorTypes.SeekerOnly,          // role changed while the socket was open
    ];

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_refusal_of_the_send_statement_reaches_the_client_unchanged(string type)
    {
        var chat = new FakeChat(() => BuddyResult<ChatMessageDto>.Fail(type, new { until = "x" }));
        var limiter = new RecordingLimiter();

        var result = await Hub().DmSend(Room, Client, "hello", chat, limiter);

        Assert.False(result.Ok);
        Assert.Equal(type, result.Type);
        Assert.NotNull(result.Data);
        Assert.Equal(1, chat.Sends);
        // 401 / 403 / 404 keep the permits (a probe is never free); a business refusal gives back BOTH: the send permit and the
        // clientMessageId marker (one permit per user and clientMessageId), so the retry of a message that stored nothing is fresh.
        var keeps = SocialErrorTypes.StatusOf(type) is 401 or 403 or 404;
        if (keeps) Assert.Empty(limiter.Released);
        else Assert.Equal(new[] { SocialSendGuard.CidKey(Me, Guid.Parse(Client)), SocialRateLimits.ChatSend(Me).Key }.Order(), limiter.Released.Order());
    }

    [Fact]
    public async Task A_stored_message_keeps_its_permit()
    {
        var chat = new FakeChat(() => BuddyResult<ChatMessageDto>.Success(new ChatMessageDto()));
        var limiter = new RecordingLimiter();

        var result = await Hub().DmSend(Room, Client, "hello", chat, limiter);

        Assert.True(result.Ok);
        Assert.Equal(SocialSendGuard.CidKey(Me, Guid.Parse(Client)), limiter.Taken[0]);
        Assert.Equal(SocialRateLimits.ChatSend(Me).Key, limiter.Taken[1]);
        Assert.Equal(2, limiter.Taken.Count);
        Assert.Empty(limiter.Released);
    }

    [Fact]
    public async Task A_spent_send_limit_refuses_before_the_statement()
    {
        var chat = new FakeChat(() => BuddyResult<ChatMessageDto>.Success(new ChatMessageDto()));
        var limiter = new RecordingLimiter();
        limiter.Deny.Add("social:chatsend:");

        var result = await Hub().DmSend(Room, Client, "hello", chat, limiter);

        Assert.Equal(SocialErrorTypes.TooManyRequests, result.Type);
        Assert.Equal(0, chat.Sends);
    }

    [Theory]
    [InlineData("not-a-guid", null)]
    [InlineData(null, "not-a-guid")]
    [InlineData(null, "00000000-0000-0000-0000-000000000000")]
    public async Task A_bad_room_or_client_id_is_refused_before_any_work(string? room, string? client)
    {
        var chat = new FakeChat(() => BuddyResult<ChatMessageDto>.Success(new ChatMessageDto()));
        var limiter = new RecordingLimiter();

        var result = await Hub().DmSend(room ?? Room, client ?? Client, "hello", chat, limiter);

        Assert.Equal(SocialErrorTypes.RoomNotFound, result.Type);
        Assert.Equal(0, chat.Sends);
        Assert.Empty(limiter.Taken);
    }

    [Fact]
    public async Task A_lock_timeout_in_a_send_is_answered_as_too_many_requests_and_gives_the_permit_back()
    {
        var timeout = new Npgsql.PostgresException("lock timeout", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.LockNotAvailable);
        var chat = new FakeChat(() => throw timeout);
        var limiter = new RecordingLimiter();

        var result = await Hub().DmSend(Room, Client, "hello", chat, limiter);

        Assert.Equal(SocialErrorTypes.TooManyRequests, result.Type);
        Assert.Equal(2, chat.Sends);
        Assert.Equal(2, limiter.Released.Count);
    }

    [Fact]
    public async Task DmRead_asks_the_room_budget_then_the_user_budget_and_answers_throttled_when_spent()
    {
        var chat = new FakeChat(() => BuddyResult<ChatMessageDto>.Success(new ChatMessageDto()));
        var limiter = new RecordingLimiter();
        var room = Guid.Parse(Room);

        var ok = await Hub().DmRead(Room, 5, chat, limiter);
        Assert.True(ok.Ok);
        Assert.Equal(1, chat.Reads);
        Assert.Equal([OutingRateLimits.DmReadRoom(Me, room).Key, OutingRateLimits.DmReadUser(Me).Key], limiter.Taken);
        Assert.Equal(30, OutingRateLimits.DmReadRoom(Me, room).Max);
        Assert.Equal(240, OutingRateLimits.DmReadUser(Me).Max);
        Assert.Equal(TimeSpan.FromMinutes(1), OutingRateLimits.DmReadUser(Me).Window);

        limiter.Deny.Add("outing:dmread:");
        var throttled = await Hub().DmRead(Room, 6, chat, limiter);
        Assert.True(throttled.Throttled);
        Assert.Equal(1, chat.Reads);
    }

    [Theory]
    [InlineData(nameof(ChatHub.DmSend))]
    [InlineData(nameof(ChatHub.DmRead))]
    [InlineData(nameof(ChatHub.WatchOuting))]
    [InlineData(nameof(ChatHub.UnwatchOuting))]
    public async Task A_non_seeker_never_reaches_a_seeker_method(string method)
    {
        var filter = new SocialHubFilter();
        var hub = Hub(role: UserRoles.StayOwner);
        var info = typeof(ChatHub).GetMethod(method)!;
        var context = new HubInvocationContext(hub.Context, new ServiceCollection().BuildServiceProvider(), hub, info, []);
        var reached = false;

        var answer = await filter.InvokeMethodAsync(context, _ => { reached = true; return ValueTask.FromResult<object?>(null); });

        Assert.False(reached);
        if (method == nameof(ChatHub.DmSend))
            Assert.Equal(SocialErrorTypes.SeekerOnly, Assert.IsType<DmSendResultDto>(answer).Type);
        else if (method == nameof(ChatHub.WatchOuting))
            Assert.False(Assert.IsType<bool>(answer));
        else
            Assert.Null(answer);
    }

    [Theory]
    [InlineData(nameof(ChatHub.DmSend), true)]
    [InlineData(nameof(ChatHub.JoinDistrict), false)]
    [InlineData(nameof(ChatHub.JoinConversation), false)]
    [InlineData(nameof(ChatHub.SubscribeTaxiRequest), false)]
    public void The_filter_covers_exactly_the_seeker_methods(string method, bool seekerOnly)
        => Assert.Equal(seekerOnly, SocialHubFilter.IsSeekerMethod(method));

    [Fact]
    public async Task A_seeker_passes_the_filter()
    {
        var hub = Hub();
        var context = new HubInvocationContext(hub.Context, new ServiceCollection().BuildServiceProvider(), hub, typeof(ChatHub).GetMethod(nameof(ChatHub.DmRead))!, []);
        var reached = false;
        await new SocialHubFilter().InvokeMethodAsync(context, _ => { reached = true; return ValueTask.FromResult<object?>(null); });
        Assert.True(reached);
    }

    // The hub must not carry a second copy of a gate: it only talks to the one chat service.
    [Fact]
    public void The_hub_has_no_sql_and_no_gate_of_its_own_for_chat()
    {
        var src = EdgeSources.Read("RentNearBy.Api", "Hubs", "ChatHub.cs");
        var send = src[src.IndexOf("public async Task<DmSendResultDto> DmSend(", StringComparison.Ordinal)..src.IndexOf("private static DmSendResultDto Fail(", StringComparison.Ordinal)];

        Assert.Contains("chat.SendAsync(me, room, client, text ?? string.Empty, Context.ConnectionAborted)", send);
        Assert.Contains("chat.ReadAsync(me, room, seq, Context.ConnectionAborted)", send);
        // The db is only handed through to the shared guard (one place for REST and hub), never queried by the hub itself.
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(send, "ApplicationDbContext").Count);
        Assert.Contains("SocialSendGuard.PreflightAsync(db, me,", send);
        Assert.DoesNotContain("db.", send);
        Assert.DoesNotContain("SqlQueryRaw", send);
        Assert.DoesNotContain("LockedAt", send);
        Assert.DoesNotContain("HiddenByAdminAt", send);
        Assert.Contains("SocialRateLimits.ChatSendGivesBack(result.ErrorType!)", send);
    }

    [Fact]
    public void Every_public_hub_method_that_takes_an_id_checks_the_caller()
    {
        var methods = typeof(ChatHub).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName && !m.IsVirtual).ToList();
        var src = EdgeSources.Read("RentNearBy.Api", "Hubs", "ChatHub.cs");
        // Joining a group needs the caller id (and a membership answer); leaving one never does.
        foreach (var joining in new[] { "DmSend", "DmRead", "JoinConversation", "WatchOuting", "SubscribeTaxiRequest" })
        {
            Assert.Contains(methods, m => m.Name == joining);
            var start = src.IndexOf($" {joining}(", StringComparison.Ordinal);
            var body = src[start..Math.Min(src.Length, start + 700)];
            Assert.Contains("TryGetUserId(Context.User!", body);
        }
    }
}
