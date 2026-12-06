using Microsoft.AspNetCore.Http;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Outings.Edge;
using RentNearBy.Tests.Outings.Security;

namespace RentNearBy.Tests.Social;

// B14 / S13: ONE guard, permit and refusal mapping behind the hub send and the REST send.
public class SocialSendGuardTests
{
    private static readonly Guid Me = Guid.Parse("66666666-6666-4666-8666-666666666666");

    // Counts permits per key like the real sliding log and gives a token back on release.
    private sealed class MemoryLimiter : IRateLimitService
    {
        private readonly Dictionary<string, List<string>> _held = [];
        private int _n;

        public int Count(string key) => _held.TryGetValue(key, out var l) ? l.Count : 0;

        public Task<RateLimitResult> CheckAsync(string key, int maxAttempts, TimeSpan window, int permits = 1)
        {
            var list = _held.TryGetValue(key, out var l) ? l : _held[key] = [];
            if (list.Count + permits > maxAttempts) return Task.FromResult(new RateLimitResult(false, 0, TimeSpan.FromSeconds(5)));
            var token = $"t{++_n}";
            list.Add(token);
            return Task.FromResult(new RateLimitResult(true, maxAttempts - list.Count, null, token));
        }

        public Task ReleaseAsync(string key, string token)
        {
            if (_held.TryGetValue(key, out var l)) l.Remove(token);
            return Task.CompletedTask;
        }
    }

    private static Npgsql.PostgresException Timeout()
        => new("lock timeout", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.LockNotAvailable);

    [Fact]
    public async Task The_same_client_message_id_twice_costs_one_send_permit()
    {
        var limiter = new MemoryLimiter();
        var cid = Guid.NewGuid();
        var limit = SocialRateLimits.ChatSend(Me);

        var (first, _) = await SocialSendGuard.TakePermitAsync(limiter, limit, Me, cid);
        var (second, refusal) = await SocialSendGuard.TakePermitAsync(limiter, limit, Me, cid);

        Assert.Null(refusal);
        Assert.False(first!.Replay);
        Assert.True(second!.Replay);
        Assert.Equal(1, limiter.Count(limit.Key));
    }

    [Fact]
    public async Task A_refused_send_gives_the_permit_and_the_marker_back_so_a_retry_is_fresh()
    {
        var limiter = new MemoryLimiter();
        var cid = Guid.NewGuid();
        var limit = SocialRateLimits.ChatSend(Me);
        var (permit, _) = await SocialSendGuard.TakePermitAsync(limiter, limit, Me, cid);

        await permit!.GiveBackAsync();
        var (again, _) = await SocialSendGuard.TakePermitAsync(limiter, limit, Me, cid);

        Assert.Equal(1, limiter.Count(SocialSendGuard.CidKey(Me, cid)));
        Assert.False(again!.Replay);
        Assert.Equal(1, limiter.Count(limit.Key));
    }

    [Fact]
    public async Task A_spent_send_limit_refuses_as_too_many_requests_with_a_wait()
    {
        var limiter = new MemoryLimiter();
        var limit = SocialRateLimits.ChatSend(Me);
        for (var i = 0; i < limit.Max; i++) await SocialSendGuard.TakePermitAsync(limiter, limit, Me, Guid.NewGuid());

        var (permit, refusal) = await SocialSendGuard.TakePermitAsync(limiter, limit, Me, Guid.NewGuid());

        Assert.Null(permit);
        Assert.Equal(SocialErrorTypes.TooManyRequests, refusal!.Type);
        Assert.NotNull(RateLimitRetry.Of(refusal.Data));
    }

    [Fact]
    public async Task A_replayed_client_message_id_at_the_send_cap_is_a_replay_not_a_refusal()
    {
        var limiter = new MemoryLimiter();
        var limit = SocialRateLimits.ChatSend(Me);
        var cid = Guid.NewGuid();
        await SocialSendGuard.TakePermitAsync(limiter, limit, Me, cid);
        for (var i = 1; i < limit.Max; i++) await SocialSendGuard.TakePermitAsync(limiter, limit, Me, Guid.NewGuid());
        Assert.Equal(limit.Max, limiter.Count(limit.Key));

        var (permit, refusal) = await SocialSendGuard.TakePermitAsync(limiter, limit, Me, cid);

        Assert.Null(refusal);
        Assert.True(permit!.Replay);
        Assert.Equal(limit.Max, limiter.Count(limit.Key));
    }

    [Fact]
    public async Task A_new_id_over_the_cap_is_refused_and_leaves_no_marker()
    {
        var limiter = new MemoryLimiter();
        var limit = SocialRateLimits.ChatSend(Me);
        for (var i = 0; i < limit.Max; i++) await SocialSendGuard.TakePermitAsync(limiter, limit, Me, Guid.NewGuid());
        var cid = Guid.NewGuid();

        var (permit, refusal) = await SocialSendGuard.TakePermitAsync(limiter, limit, Me, cid);

        Assert.Null(permit);
        Assert.Equal(SocialErrorTypes.TooManyRequests, refusal!.Type);
        Assert.Equal(0, limiter.Count(SocialSendGuard.CidKey(Me, cid)));
    }

    [Fact]
    public void Hub_and_rest_take_the_permit_before_the_database_preflight_and_give_it_back_on_refusal()
    {
        foreach (var src in new[]
                 {
                     EdgeSources.Read("RentNearBy.Api", "Hubs", "ChatHub.cs"),
                     EdgeSources.Read("RentNearBy.Api", "Handlers", "Social", "SocialChatHandlers.cs"),
                 })
        {
            var from = src[src.IndexOf("SocialSendGuard.TakePermitAsync(", StringComparison.Ordinal)..];
            var pre = from.IndexOf("SocialSendGuard.PreflightAsync(", StringComparison.Ordinal);
            Assert.True(pre > 0);
            Assert.Contains("permit!.GiveBackAsync()", from[pre..from.IndexOf("SocialSendGuard.SendAsync(", StringComparison.Ordinal)]);
        }
    }

    [Fact]
    public async Task A_lock_timeout_is_retried_once_after_the_short_wait()
    {
        var limiter = new MemoryLimiter();
        var (permit, _) = await SocialSendGuard.TakePermitAsync(limiter, SocialRateLimits.ChatSend(Me), Me, Guid.NewGuid());
        var calls = 0;
        var waits = new List<TimeSpan>();

        var result = await SocialSendGuard.SendAsync(permit!,
            () => ++calls == 1 ? throw Timeout() : Task.FromResult(BuddyResult<ChatMessageDto>.Success(new ChatMessageDto())),
            (wait, _) => { waits.Add(wait); return Task.CompletedTask; });

        Assert.True(result.Ok);
        Assert.Equal(2, calls);
        Assert.Equal([SocialSendGuard.LockRetryDelay], waits);
        Assert.Equal(1, limiter.Count(SocialRateLimits.ChatSend(Me).Key));
    }

    [Fact]
    public async Task A_second_lock_timeout_gives_the_permits_back_and_rethrows()
    {
        var limiter = new MemoryLimiter();
        var limit = SocialRateLimits.ChatSend(Me);
        var (permit, _) = await SocialSendGuard.TakePermitAsync(limiter, limit, Me, Guid.NewGuid());
        var calls = 0;

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => SocialSendGuard.SendAsync(permit!,
            () => { calls++; throw Timeout(); },
            (_, _) => Task.CompletedTask));

        Assert.Equal(2, calls);
        Assert.Equal(0, limiter.Count(limit.Key));
    }

    public static TheoryData<string> Types =>
    [
        SocialErrorTypes.TooManyRequests, SocialErrorTypes.RoomNotFound, SocialErrorTypes.SocialOnHold,
        SocialErrorTypes.GuidelinesNotAccepted, SocialErrorTypes.ProfileRequired, SocialErrorTypes.OutingReadOnly,
    ];

    // Hub and REST map a refusal through the same record, so type, message, data and status cannot drift apart.
    [Theory]
    [MemberData(nameof(Types))]
    public async Task Hub_and_rest_map_every_refusal_identically(string type)
    {
        var data = new { retryAfterSeconds = 3 };
        var chat = new FakeChat(() => BuddyResult<ChatMessageDto>.Fail(type, data));
        var hub = HubKit.Hub(new HubCaller("c1", HubKit.Seeker(Me)), new HubGroupLog());

        var viaHub = await hub.DmSend(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "hi", chat, new MemoryLimiter());
        var refusal = new SendRefusal(type, data);

        Assert.False(viaHub.Ok);
        Assert.Equal(refusal.Type, viaHub.Type);
        Assert.Equal(refusal.Message, viaHub.Message);
        Assert.Equal(refusal.Data, viaHub.Data);
        Assert.Equal(SocialErrorTypes.StatusOf(type), Assert.IsAssignableFrom<IStatusCodeHttpResult>(refusal.ToHttp()).StatusCode);
    }

    [Fact]
    public void Hub_and_rest_both_use_the_shared_guard_and_neither_keeps_a_copy_of_the_permit_code()
    {
        foreach (var src in new[]
                 {
                     EdgeSources.Read("RentNearBy.Api", "Hubs", "ChatHub.cs"),
                     EdgeSources.Read("RentNearBy.Api", "Handlers", "Social", "SocialChatHandlers.cs"),
                 })
        {
            Assert.Contains("SocialSendGuard.PreflightAsync(", src);
            Assert.Contains("SocialSendGuard.TakePermitAsync(", src);
            Assert.Contains("SocialSendGuard.SendAsync(", src);
            Assert.DoesNotContain("new RateLimitPermits(", src[src.IndexOf("Send(", StringComparison.Ordinal)..]);
        }
    }

    [Fact]
    public void Preflight_checks_the_guidelines_before_the_profile_guard()
    {
        var src = EdgeSources.Read("RentNearBy.Api", "Handlers", "Social", "SocialSendGuard.cs");
        Assert.True(src.IndexOf("GuidelinesAcceptedAsync", StringComparison.Ordinal) < src.IndexOf("SocialSql.GuardAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void Catch_up_reads_have_their_own_budget_and_the_messages_route_uses_it()
    {
        Assert.NotEqual(OutingRateLimits.ChatCatchupWindowKey(Me, DateTime.UtcNow), OutingRateLimits.ReadWindowKey(Me, DateTime.UtcNow));
        Assert.Equal(240, OutingRateLimits.ChatCatchupPerMinute);
        Assert.Equal(30, OutingRateLimits.ChatSyncPerMinute);
        var src = EdgeSources.Read("RentNearBy.Api", "Handlers", "Social", "SocialChatHandlers.cs");
        Assert.Contains("SocialHttp.CatchupReadAsync(", src);
        Assert.Contains("afterSeq is null", src);
    }
}
