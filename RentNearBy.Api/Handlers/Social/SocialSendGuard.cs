using RentNearBy.Api.Middleware;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Api.Handlers.Social;

// ONE refusal of a chat send, mapped once for the hub (DmSendResultDto) and for REST (typed error response).
public sealed record SendRefusal(string Type, object? Data)
{
    public string Message => SocialErrorTypes.MessageOf(Type);

    public int Status => SocialErrorTypes.StatusOf(Type);

    public DmSendResultDto ToHub() => new() { Ok = false, Type = Type, Message = Message, Data = Data };

    public IResult ToHttp() => SocialHttp.Error(Type, Data);
}

// The permits one send holds. Replay = the clientMessageId was already sent in the last minute (no new send permit).
public sealed class SendPermit(RateLimitPermits lease, bool replay)
{
    public bool Replay => replay;

    public Task GiveBackAsync() => lease.ReleaseAllAsync();
}

// Additive REST answer of PUT .../read: the old `unread` plus the fields the hub answers with.
public class ChatReadAckDto : ChatReadResultDto
{
    public bool Ok { get; set; } = true;
    public long Seq { get; set; }
    public bool Throttled { get; set; }
}

// The guard, permit and error mapping of a chat send, shared by ChatHub.DmSend and SocialChatHandlers.Send.
public static class SocialSendGuard
{
    public static readonly TimeSpan CidWindow = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(150);

    public static string CidKey(Guid me, Guid clientMessageId) => $"social:chatcid:{me}:{clientMessageId}";

    // Spec 25 (guidelines) then the profile guard, run AFTER the send permit (a cheap Redis call) so a flooding user costs no DB
    // query past the cap; the caller gives the permit back on a refusal. A null db (unit tests) skips it.
    public static async Task<SendRefusal?> PreflightAsync(ApplicationDbContext? db, Guid me, CancellationToken ct)
    {
        if (db is null) return null;
        if (!await SocialSql.GuidelinesAcceptedAsync(db, me, ct)) return new SendRefusal(SocialErrorTypes.GuidelinesNotAccepted, null);
        return await SocialSql.GuardAsync(db, me, false, ct) is { } fail ? new SendRefusal(fail.Type, fail.Data) : null;
    }

    // The send permit is taken first; a clientMessageId seen in the last 60 s is a replay and gives it straight back, so a hub
    // timeout followed by a REST retry with the same id never costs two permits. Replays have their own small bucket.
    public static async Task<(SendPermit? Permit, SendRefusal? Refusal)> TakePermitAsync(
        IRateLimitService limiter, BuddyRateLimit sendLimit, Guid me, Guid clientMessageId)
    {
        var lease = new RateLimitPermits(limiter);
        // The marker comes first: a replay of a stored message never touches (or waits on) the send limit.
        var first = await lease.TakeAsync(CidKey(me, clientMessageId), 1, CidWindow);
        if (!first.IsAllowed)
        {
            var replay = OutingRateLimits.ChatReplay(me);
            var again = await limiter.CheckAsync(replay.Key, replay.Max, replay.Window);
            return again.IsAllowed
                ? (new SendPermit(new RateLimitPermits(limiter), true), null)
                : (null, new SendRefusal(SocialErrorTypes.TooManyRequests, RateLimitRetry.Data(again.RetryAfter, replay.Window)));
        }

        // A denied send permit releases the marker too (RateLimitPermits), so the retry is fresh.
        var taken = await lease.TakeAsync(sendLimit.Key, sendLimit.Max, sendLimit.Window);
        return taken.IsAllowed
            ? (new SendPermit(lease, false), null)
            : (null, new SendRefusal(SocialErrorTypes.TooManyRequests, RateLimitRetry.Data(taken.RetryAfter, sendLimit.Window)));
    }

    // Runs the send; a lock timeout is retried once after a short wait (the service is idempotent per clientMessageId).
    // A throw gives every permit back; the caller gives them back on a refusal that stored nothing.
    public static async Task<BuddyResult<ChatMessageDto>> SendAsync(
        SendPermit permit, Func<Task<BuddyResult<ChatMessageDto>>> send, Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken ct = default)
    {
        try
        {
            try
            {
                return await send();
            }
            catch (Exception ex) when (LockTimeoutMiddleware.IsLockTimeout(ex))
            {
                await (delay ?? ((wait, token) => Task.Delay(wait, token)))(LockRetryDelay, ct);
                return await send();
            }
        }
        catch
        {
            await permit.GiveBackAsync();
            throw;
        }
    }

    // The two read-mark limits as one lease: a denial of the second gives the first permit back, so one refused call burns nothing.
    public static async Task<(RateLimitResult? Denied, RateLimitPermits Lease)> TakeReadAsync(IRateLimitService limiter, Guid me, Guid room)
    {
        var lease = new RateLimitPermits(limiter);
        foreach (var limit in new[] { OutingRateLimits.DmReadRoom(me, room), OutingRateLimits.DmReadUser(me) })
        {
            var taken = await lease.TakeAsync(limit.Key, limit.Max, limit.Window);
            if (!taken.IsAllowed) return (taken, lease);
        }
        return (null, lease);
    }

    public static int RetryAfterMs(TimeSpan? retryAfter)
        => (int)Math.Clamp(Math.Ceiling(retryAfter?.TotalMilliseconds ?? 1000), 250, 60_000);
}
