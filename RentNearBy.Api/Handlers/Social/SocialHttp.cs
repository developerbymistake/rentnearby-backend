using RentNearBy.Api.Middleware;
using System.Security.Claims;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Social;

// Shared HTTP helpers of the social, outing and friend routes: typed errors (SocialErrorTypes), read and write wrappers
// with the rate limits and the ProfileRequired / SocialOnHold guard.
// Reads: ONE fixed-window counter per user per minute (one Redis command). Writes: the attempt permit first (never
// given back), then the route quota (given back on a business refusal), then the per-IP quota only for a new account.
public static class SocialHttp
{
    private static readonly TimeSpan ReadWindow = TimeSpan.FromMinutes(1);

    public static IResult Error(string type, object? data = null)
        => ErrorResponse(SocialErrorTypes.StatusOf(type), SocialErrorTypes.MessageOf(type), type, data);

    public static IResult From<T>(BuddyResult<T> result) => result.Ok ? OkResponse(result.Value!) : Error(result.ErrorType!, result.ErrorData);

    public static IResult Empty() => OkResponse(new { });

    public static async Task<IResult> ReadAsync(
        ClaimsPrincipal principal, IRateLimitService limiter, HttpContext http, Func<Guid, Task<IResult>> action)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await ReadLimitAsync(http, OutingRateLimits.ReadWindowKey(me, DateTime.UtcNow), OutingRateLimits.ReadsPerMinute) is { } denied)
            return denied;
        return await action(me);
    }

    // The feed's own limit replaces the generic read limit (still one counter, one command).
    public static async Task<IResult> FeedReadAsync(ClaimsPrincipal principal, HttpContext http, Func<Guid, Task<IResult>> action)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await ReadLimitAsync(http, OutingRateLimits.FeedWindowKey(me, DateTime.UtcNow), OutingRateLimits.FeedReadsPerMinute) is { } denied)
            return denied;
        return await action(me);
    }

    // GET messages with afterSeq (gap fill after a missed event): its own counter, never the shared read budget.
    public static async Task<IResult> CatchupReadAsync(ClaimsPrincipal principal, HttpContext http, Func<Guid, Task<IResult>> action)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await ReadLimitAsync(http, OutingRateLimits.ChatCatchupWindowKey(me, DateTime.UtcNow), OutingRateLimits.ChatCatchupPerMinute) is { } denied)
            return denied;
        return await action(me);
    }

    public static async Task<IResult?> ReadLimitAsync(HttpContext http, string windowKey, int max)
    {
        var reads = http.RequestServices.GetRequiredService<IReadLimiter>();
        var hit = await reads.HitAsync(windowKey, max, ReadWindow);
        return hit.IsAllowed ? null : Denied(http, hit.RetryAfter, ReadWindow);
    }

    // touchesOther = join send, room create, public create, friend request: the social hold applies (403 SocialOnHold {until}).
    public static async Task<IResult> WriteAsync(
        ClaimsPrincipal principal, ApplicationDbContext db, IRateLimitService limiter, HttpContext http, BuddyRateLimit limit,
        bool touchesOther, Func<Guid, Task<IResult>> action, CancellationToken ct, bool keepOnFailure = false)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;
        if (await SocialSql.GuardAsync(db, me, touchesOther, ct) is { } fail) return Error(fail.Type, fail.Data);
        return await BuddyHttp.ActionLimitAsync(limiter, http, limit, () => action(me), keepOnFailure: keepOnFailure);
    }

    // Order: attempt permit (kept), route quota (given back like BuddyHttp.ActionLimitAsync), per-IP quota only while
    // the account is younger than 24 h. ipQuota is one of OutingRateLimits.CreateIp / JoinSendIp / FriendRequestIp /
    // LinkRedeemIp; null = the route has no per-IP tier. attemptTaken = the handler already took AttemptAsync itself
    // (before its first SQL), so the permit is not charged twice.
    public static async Task<IResult> WriteWithIpAsync(
        IRateLimitService limiter, HttpContext http, Guid userId, DateTime accountCreatedAtUtc, BuddyRateLimit quota,
        Func<string, BuddyRateLimit>? ipQuota, Func<Task<IResult>> action, bool attemptTaken = false)
    {
        if (!attemptTaken && await AttemptAsync(limiter, http, userId) is { } tooMany) return tooMany;

        var lease = new RateLimitPermits(limiter);
        if (await BuddyHttp.TakeAsync(lease, http, quota) is { } overQuota) return overQuota;
        if (ipQuota is not null && OutingRateLimits.UsesIpKey(accountCreatedAtUtc, DateTime.UtcNow)
            && await BuddyHttp.TakeAsync(lease, http, ipQuota(ClientIp(http))) is { } overIp)
            return overIp;

        IResult result;
        try
        {
            result = await action();
        }
        catch
        {
            await lease.ReleaseAllAsync();
            throw;
        }
        if (BuddyHttp.GivesPermitBack(result)) await lease.ReleaseAllAsync();
        return result;
    }

    // Routes with no signed-in caller (link pages, anonymous acks): the per-IP limit is the only tier.
    public static async Task<IResult?> IpLimitAsync(IRateLimitService limiter, HttpContext http, Func<string, BuddyRateLimit> ipQuota)
    {
        var limit = ipQuota(ClientIp(http));
        var taken = await limiter.CheckAsync(limit.Key, limit.Max, limit.Window);
        return taken.IsAllowed ? null : Denied(http, taken.RetryAfter, limit.Window);
    }

    // The non-refundable attempt permit: a probe that ends in 400 / 404 / 409 still costs it.
    public static async Task<IResult?> AttemptAsync(IRateLimitService limiter, HttpContext http, Guid userId)
    {
        var attempt = OutingRateLimits.Attempt(userId);
        var taken = await limiter.CheckAsync(attempt.Key, attempt.Max, attempt.Window);
        return taken.IsAllowed ? null : Denied(http, taken.RetryAfter, attempt.Window);
    }

    // The address after the trusted proxy hop (ForwardedHeaders with Proxy:TrustedNetworks, ForwardLimit 1).
    public static string ClientIp(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    // For limits: one IPv6 /64 is one caller, as a host can change the rest of its address at will.
    public static string ClientIpKey(HttpContext http) => OutingRateLimits.IpKey(ClientIp(http));

    public static IResult Invalid(FluentValidation.Results.ValidationResult validation)
        => BadRequestResponse(validation.Errors.FirstOrDefault()?.ErrorMessage ?? "Invalid request.");

    // A refusal that names its own wait sends it as Retry-After too. A refusal with data but no wait has no known end,
    // so the lock-wait default must not stand there either.
    public static void StampWait(HttpContext http, object? data)
    {
        if (data is null) return;
        if (RateLimitRetry.Of(data) is { } seconds) http.Response.Headers["Retry-After"] = seconds.ToString();
        else http.Items[LockTimeoutMiddleware.NoDefaultRetryKey] = true;
    }

    private static IResult Denied(HttpContext http, TimeSpan? retryAfter, TimeSpan window)
    {
        LockTimeoutMiddleware.StampRetryAfter(http, retryAfter);
        return Error(SocialErrorTypes.TooManyRequests, RateLimitRetry.Data(retryAfter, window));
    }
}
