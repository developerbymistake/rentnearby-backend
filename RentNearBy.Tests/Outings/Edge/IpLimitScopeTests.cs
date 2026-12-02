using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Tests.Outings.Edge;

// Records every key a request takes, in order, and what it gave back.
internal sealed class RecordingLimiter : IRateLimitService, IReadLimiter
{
    public List<string> Taken { get; } = [];
    public List<string> Released { get; } = [];
    public List<string> Hits { get; } = [];
    public HashSet<string> Deny { get; } = [];

    public Task<RateLimitResult> CheckAsync(string key, int maxAttempts, TimeSpan window, int permits = 1)
    {
        if (Deny.Any(key.StartsWith)) return Task.FromResult(new RateLimitResult(false, 0, TimeSpan.FromSeconds(7)));
        Taken.Add(key);
        return Task.FromResult(new RateLimitResult(true, maxAttempts - 1, null, "t:" + key));
    }

    public Task ReleaseAsync(string key, string token)
    {
        Released.Add(key);
        return Task.CompletedTask;
    }

    public Task<RateLimitResult> HitAsync(string windowKey, int max, TimeSpan window)
    {
        Hits.Add(windowKey);
        return Task.FromResult(Deny.Any(windowKey.StartsWith)
            ? new RateLimitResult(false, 0, TimeSpan.FromSeconds(42))
            : new RateLimitResult(true, max - 1, null));
    }
}

internal static class EdgeHttp
{
    public static DefaultHttpContext Context(RecordingLimiter limiter, string ip = "203.0.113.9")
    {
        var services = new ServiceCollection();
        services.AddSingleton<IReadLimiter>(limiter);
        services.AddLogging();
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        return http;
    }

    public static int Status(IResult result) => ((IStatusCodeHttpResult)result).StatusCode ?? 200;
}

// R-M5: a per-IP key is taken ONLY for an account younger than 24 h (and on routes with no signed-in caller); an
// established account behind carrier NAT never shares a bucket with its neighbours. IPv6 is keyed by its /64.
public class IpLimitScopeTests
{
    private static readonly Guid Me = Guid.Parse("22222222-2222-4222-8222-222222222222");

    [Fact]
    public async Task An_established_account_takes_the_attempt_and_the_quota_and_no_ip_key()
    {
        var limiter = new RecordingLimiter();
        var result = await SocialHttp.WriteWithIpAsync(limiter, EdgeHttp.Context(limiter), Me, DateTime.UtcNow.AddDays(-30),
            OutingRateLimits.Create(Me), OutingRateLimits.CreateIp, () => Task.FromResult(OkResponse(new { })));

        Assert.Equal(200, EdgeHttp.Status(result));
        Assert.Equal([OutingRateLimits.Attempt(Me).Key, OutingRateLimits.Create(Me).Key], limiter.Taken);
        Assert.DoesNotContain(limiter.Taken, k => k.Contains(":ip:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_account_under_24_hours_also_takes_the_ip_key_of_its_real_address()
    {
        var limiter = new RecordingLimiter();
        await SocialHttp.WriteWithIpAsync(limiter, EdgeHttp.Context(limiter, "203.0.113.9"), Me, DateTime.UtcNow.AddHours(-23),
            OutingRateLimits.JoinSend(Me), OutingRateLimits.JoinSendIp, () => Task.FromResult(OkResponse(new { })));

        Assert.Equal(
            [OutingRateLimits.Attempt(Me).Key, OutingRateLimits.JoinSend(Me).Key, OutingRateLimits.JoinSendIp("203.0.113.9").Key],
            limiter.Taken);
    }

    [Fact]
    public async Task A_route_without_an_ip_tier_never_takes_one_even_for_a_new_account()
    {
        var limiter = new RecordingLimiter();
        await SocialHttp.WriteWithIpAsync(limiter, EdgeHttp.Context(limiter), Me, DateTime.UtcNow,
            OutingRateLimits.Write(Me), null, () => Task.FromResult(OkResponse(new { })));

        Assert.Equal(2, limiter.Taken.Count);
    }

    [Fact]
    public async Task A_full_ip_bucket_refuses_with_429_gives_the_quota_back_and_keeps_the_attempt()
    {
        var limiter = new RecordingLimiter();
        limiter.Deny.Add("outing:create:ip:");
        var http = EdgeHttp.Context(limiter);
        var ran = false;

        var result = await SocialHttp.WriteWithIpAsync(limiter, http, Me, DateTime.UtcNow, OutingRateLimits.Create(Me), OutingRateLimits.CreateIp,
            () => { ran = true; return Task.FromResult(OkResponse(new { })); });

        Assert.Equal(429, EdgeHttp.Status(result));
        Assert.False(ran);
        Assert.Equal("7", http.Response.Headers["Retry-After"].ToString());
        Assert.Equal([OutingRateLimits.Create(Me).Key], limiter.Released);
    }

    [Fact]
    public async Task Link_pages_have_only_the_ip_tier()
    {
        var limiter = new RecordingLimiter();
        Assert.Null(await SocialHttp.IpLimitAsync(limiter, EdgeHttp.Context(limiter, "198.51.100.4"), OutingRateLimits.LinkPageIp));
        Assert.Equal([OutingRateLimits.LinkPageIp("198.51.100.4").Key], limiter.Taken);
    }

    [Theory]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2:1:2:3:4", true)]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1", false)]
    [InlineData("203.0.113.9", "203.0.113.10", false)]
    [InlineData("::ffff:203.0.113.9", "203.0.113.9", true)]
    public void Ipv6_is_keyed_by_its_64_network_and_ipv4_by_the_address(string a, string b, bool same)
        => Assert.Equal(same, OutingRateLimits.IpKey(a) == OutingRateLimits.IpKey(b));

    [Fact]
    public void The_address_is_the_one_after_the_trusted_proxy_hop()
    {
        var limiter = new RecordingLimiter();
        Assert.Equal("203.0.113.9", SocialHttp.ClientIp(EdgeHttp.Context(limiter)));
        Assert.Equal("unknown", SocialHttp.ClientIp(new DefaultHttpContext()));
        // No handler reads the forwarded header itself: the one reader is the framework middleware (ProxyTrust).
        foreach (var (path, text) in RentNearBy.Tests.Support.Outings.OutingModel.Sources("RentNearBy.Api", "Handlers"))
            Assert.False(text.Contains("X-Forwarded-For", StringComparison.OrdinalIgnoreCase), path);
    }
}

// R-S16: every write takes the NON-refundable attempt permit first, then its refundable quota.
public class OutingRateLimitsPinTests
{
    private static readonly Guid Me = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task A_refused_write_gives_the_quota_back_and_keeps_the_attempt()
    {
        var limiter = new RecordingLimiter();
        var result = await SocialHttp.WriteWithIpAsync(limiter, EdgeHttp.Context(limiter), Me, DateTime.UtcNow.AddDays(-9),
            OutingRateLimits.Create(Me), OutingRateLimits.CreateIp, () => Task.FromResult(ErrorResponse(409, "full", "TripFull")));

        Assert.Equal(409, EdgeHttp.Status(result));
        Assert.Equal([OutingRateLimits.Create(Me).Key], limiter.Released);
        Assert.DoesNotContain(OutingRateLimits.Attempt(Me).Key, limiter.Released);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task A_probe_on_a_foreign_or_hidden_id_keeps_both_permits(int status)
    {
        var limiter = new RecordingLimiter();
        await SocialHttp.WriteWithIpAsync(limiter, EdgeHttp.Context(limiter), Me, DateTime.UtcNow.AddDays(-9),
            OutingRateLimits.Write(Me), null, () => Task.FromResult(ErrorResponse(status, "no", "TripNotFound")));

        Assert.Empty(limiter.Released);
    }

    [Fact]
    public async Task A_spent_attempt_bucket_refuses_before_the_quota_and_before_the_action()
    {
        var limiter = new RecordingLimiter();
        limiter.Deny.Add("outing:try:");
        var ran = false;

        var result = await SocialHttp.WriteWithIpAsync(limiter, EdgeHttp.Context(limiter), Me, DateTime.UtcNow.AddDays(-9),
            OutingRateLimits.Create(Me), OutingRateLimits.CreateIp, () => { ran = true; return Task.FromResult(OkResponse(new { })); });

        Assert.Equal(429, EdgeHttp.Status(result));
        Assert.False(ran);
        Assert.Empty(limiter.Taken);
    }

    // SEC-8 seam: a handler that took AttemptAsync itself (before its first SQL) is not charged a second time.
    [Fact]
    public async Task With_the_attempt_already_taken_the_wrapper_takes_only_the_quota_tiers()
    {
        var limiter = new RecordingLimiter();
        var http = EdgeHttp.Context(limiter);
        Assert.Null(await SocialHttp.AttemptAsync(limiter, http, Me));

        var result = await SocialHttp.WriteWithIpAsync(limiter, http, Me, DateTime.UtcNow, OutingRateLimits.Create(Me), OutingRateLimits.CreateIp,
            () => Task.FromResult(OkResponse(new { })), attemptTaken: true);

        Assert.Equal(200, EdgeHttp.Status(result));
        Assert.Equal(
            [OutingRateLimits.Attempt(Me).Key, OutingRateLimits.Create(Me).Key, OutingRateLimits.CreateIp("203.0.113.9").Key],
            limiter.Taken);
    }

    [Fact]
    public async Task With_the_attempt_already_taken_a_spent_attempt_bucket_is_not_asked_again()
    {
        var limiter = new RecordingLimiter();
        limiter.Deny.Add("outing:try:");
        var ran = false;

        var result = await SocialHttp.WriteWithIpAsync(limiter, EdgeHttp.Context(limiter), Me, DateTime.UtcNow.AddDays(-9),
            OutingRateLimits.Write(Me), null, () => { ran = true; return Task.FromResult(ErrorResponse(409, "full", "TripFull")); }, attemptTaken: true);

        Assert.Equal(409, EdgeHttp.Status(result));
        Assert.True(ran);
        Assert.Equal([OutingRateLimits.Write(Me).Key], limiter.Taken);
        Assert.Equal([OutingRateLimits.Write(Me).Key], limiter.Released);
    }

    [Fact]
    public async Task An_exception_gives_the_quota_back()
    {
        var limiter = new RecordingLimiter();
        await Assert.ThrowsAsync<InvalidOperationException>(() => SocialHttp.WriteWithIpAsync(limiter, EdgeHttp.Context(limiter), Me,
            DateTime.UtcNow.AddDays(-9), OutingRateLimits.Create(Me), null, () => throw new InvalidOperationException("boom")));

        Assert.Equal([OutingRateLimits.Create(Me).Key], limiter.Released);
    }

    [Fact]
    public void The_attempt_permit_is_30_a_minute_per_user()
    {
        var attempt = OutingRateLimits.Attempt(Me);
        Assert.Equal($"outing:try:{Me}", attempt.Key);
        Assert.Equal(30, attempt.Max);
        Assert.Equal(TimeSpan.FromMinutes(1), attempt.Window);
    }

    [Fact]
    public async Task A_read_is_one_window_hit_and_a_full_window_answers_429_with_retry_after()
    {
        var limiter = new RecordingLimiter();
        var http = EdgeHttp.Context(limiter);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, Me.ToString())], "test"));

        var ok = await SocialHttp.ReadAsync(user, limiter, http, _ => Task.FromResult(OkResponse(new { })));
        Assert.Equal(200, EdgeHttp.Status(ok));
        Assert.Single(limiter.Hits);
        Assert.Empty(limiter.Taken);

        limiter.Deny.Add("outing:feed:");
        var denied = await SocialHttp.FeedReadAsync(user, http, _ => Task.FromResult(OkResponse(new { })));
        Assert.Equal(429, EdgeHttp.Status(denied));
        Assert.Equal("42", http.Response.Headers["Retry-After"].ToString());
    }

    // Both tiers on every write route: a handler of the feature never calls the bare quota helper. It goes through
    // SocialHttp.WriteAsync / WriteWithIpAsync, or takes SocialHttp.AttemptAsync itself right before the quota.
    [Fact]
    public void Every_write_wrapper_of_the_feature_takes_the_attempt_permit_first()
    {
        string[][] folders =
        [
            ["RentNearBy.Api", "Handlers", "Trips"], ["RentNearBy.Api", "Handlers", "Friends"],
            ["RentNearBy.Api", "Handlers", "Requests"], ["RentNearBy.Api", "Handlers", "Social"],
        ];
        var offenders = new List<string>();
        foreach (var (path, text) in folders.SelectMany(f => RentNearBy.Tests.Support.Outings.OutingModel.Sources(f)))
        {
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("BuddyHttp.ActionLimitAsync(", StringComparison.Ordinal)) continue;
                var before = string.Join('\n', lines[Math.Max(0, i - 6)..i]);
                if (!before.Contains("AttemptAsync(", StringComparison.Ordinal))
                    offenders.Add($"{Path.GetFileName(path)}:{i + 1}");
            }
        }
        Assert.True(offenders.Count == 0, "Write routes with no attempt permit: " + string.Join(", ", offenders));
    }
}
