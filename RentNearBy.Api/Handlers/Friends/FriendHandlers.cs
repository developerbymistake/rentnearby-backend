using System.Security.Claims;
using FluentValidation;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Friends;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Friends;

// /friends routes (06 section 3.4). Thin: validate, rate limit, call the service, map the answer.
public static class FriendHandlers
{
    public const int RequestsPageMax = 50;
    public const int FriendsPageMax = 50;
    public const int FriendsPageDefault = 30;

    public static async Task<IResult> Find(
        FindFriendRequest request, IValidator<FindFriendRequest> validator, ClaimsPrincipal principal,
        FriendFindService finder, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return BuddyHttp.Invalid(validation);

        var lease = new RateLimitPermits(limiter);
        if (await BuddyHttp.TakeAsync(lease, http, FriendRateLimitKeys.Find(me)) is { } denied) return denied;
        var ip = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (await BuddyHttp.TakeAsync(lease, http, FriendRateLimitKeys.FindIp(OutingRateLimits.IpKey(ip))) is { } ipDenied)
        {
            await lease.ReleaseAllAsync();
            return ipDenied;
        }
        return OkResponse(await finder.FindAsync(me, request.Query, ct));
    }

    // Attempt permit FIRST (before any SQL), then the Redis abuse brake, then (account under 24 h) the per-IP lease; the last
    // two are given back on a business refusal. The plan cap is the SQL count in the service alone (FriendDailyLimit).
    // ComputeFrom keeps the head, so the service reads no second head.
    public static async Task<IResult> SendRequest(
        SendFriendRequestBody request, IValidator<SendFriendRequestBody> validator, ClaimsPrincipal principal,
        FriendRequestService requests, IOutingLimitFacts facts, ISeekerLimits seekerLimits, IRateLimitService limiter,
        HttpContext http, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return BuddyHttp.Invalid(validation);
        if (request.ToUserId == me) return BuddyHttp.Error(FriendErrorTypes.SelfRequest);
        if (await SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;
        if (await facts.HeadAsync(me, ct) is not { } head) return UnauthorizedResponse();
        var limits = seekerLimits.ComputeFrom(head);

        return await SocialHttp.WriteWithIpAsync(limiter, http, me, head.AccountCreatedAt,
            FriendRateLimitKeys.Request(me, limits.FriendRequestsPerDay), OutingRateLimits.FriendRequestIp, async () =>
            {
                var source = FriendRequestSources.FromWire(request.Source) ?? FriendRequestSources.Search;
                var result = await requests.SendAsync(me, request.ToUserId, source, request.ClientRequestId, ct);
                SocialHttp.StampWait(http, result.ErrorData);
                if (!result.Ok) return BuddyHttp.Error(result.ErrorType!, result.ErrorData);
                var outcome = result.Value!;
                return outcome.Kind switch
                {
                    SendKind.Created => CreatedResponse(outcome.Request!, $"/api/v1/friends/requests/{outcome.Request!.RequestId}"),
                    SendKind.Existing => OkResponse(outcome.Request!),
                    _ => OkResponse(outcome.Accepted!),
                };
            }, attemptTaken: true);
    }

    public static async Task<IResult> GetRequests(
        ClaimsPrincipal principal, FriendListService lists, IRateLimitService limiter, HttpContext http, CancellationToken ct,
        string? box = null, string? cursor = null, int? limit = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (box is not (FriendRequestBoxes.Received or FriendRequestBoxes.Sent)) return BadRequestResponse("Box must be received or sent");
        if (!BuddyHttp.TryKeyset(cursor, out var key)) return BuddyHttp.BadCursor();
        if (await BuddyHttp.ReadLimitAsync(limiter, http, FriendRateLimitKeys.Read(me)) is { } denied) return denied;
        var take = BuddyHttp.ClampLimit(limit, RequestsPageMax, RequestsPageMax);
        return box == FriendRequestBoxes.Received
            ? OkResponse(await lists.ReceivedAsync(me, key, take, ct))
            : OkResponse(await lists.SentAsync(me, key, take, ct));
    }

    public static Task<IResult> Accept(
        Guid id, ClaimsPrincipal principal, FriendRequestService requests, IRateLimitService limiter, HttpContext http, CancellationToken ct)
        => WriteAsync(principal, limiter, http, async me =>
        {
            var result = await requests.AcceptAsync(me, id, ct);
            return result.Ok ? OkResponse(result.Value!) : BuddyHttp.Error(result.ErrorType!, result.ErrorData);
        });

    public static Task<IResult> Decline(
        Guid id, ClaimsPrincipal principal, FriendRequestService requests, IRateLimitService limiter, HttpContext http, CancellationToken ct)
        => WriteAsync(principal, limiter, http, async me =>
            await requests.DeclineAsync(me, id, ct) ? NoContentResponse() : BuddyHttp.Error(FriendErrorTypes.RequestEnded));

    public static Task<IResult> Cancel(
        Guid id, ClaimsPrincipal principal, FriendRequestService requests, IRateLimitService limiter, HttpContext http, CancellationToken ct)
        => WriteAsync(principal, limiter, http, async me =>
        {
            var result = await requests.CancelAsync(me, id, ct);
            return result.Ok ? NoContentResponse() : BuddyHttp.Error(result.ErrorType!, result.ErrorData);
        });

    public static async Task<IResult> GetFriends(
        ClaimsPrincipal principal, FriendListService lists, IRateLimitService limiter, HttpContext http, CancellationToken ct,
        string? q = null, string? cursor = null, int? limit = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (q is { Length: > 40 }) return BadRequestResponse("Search is too long");
        if (!BuddyHttp.TryNameCursor(cursor, out var key)) return BuddyHttp.BadCursor();
        if (await BuddyHttp.ReadLimitAsync(limiter, http, FriendRateLimitKeys.Read(me)) is { } denied) return denied;
        var take = BuddyHttp.ClampLimit(limit, FriendsPageDefault, FriendsPageMax);
        return OkResponse(await lists.FriendsAsync(me, q, key, take, ct));
    }

    public static async Task<IResult> Explore(
        ClaimsPrincipal principal, IOutingLimitFacts facts, ISeekerLimits seekerLimits, IPeopleReader people,
        IRateLimitService limiter, HttpContext http, CancellationToken ct, string? cursor = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await BuddyHttp.ReadLimitAsync(limiter, http, FriendRateLimitKeys.Read(me)) is { } denied) return denied;
        if (await facts.HeadAsync(me, ct) is not { } head) return UnauthorizedResponse();
        var outcome = await people.ExplorePageAsync(PeopleViewer.Of(head, seekerLimits.ComputeFrom(head)), cursor, ct);
        return outcome.Ok ? OkResponse(outcome.Value!) : SocialHttp.Error(outcome.ErrorType!, outcome.ErrorData);
    }

    public static Task<IResult> Remove(
        Guid userId, ClaimsPrincipal principal, FriendListService lists, IRateLimitService limiter, HttpContext http, CancellationToken ct)
        => WriteAsync(principal, limiter, http, async me =>
        {
            await lists.RemoveAsync(me, userId, ct);
            return NoContentResponse();
        });

    public static async Task<IResult> Quota(
        ClaimsPrincipal principal, FriendQuotaReader quota, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await BuddyHttp.ReadLimitAsync(limiter, http, FriendRateLimitKeys.Read(me)) is { } denied) return denied;
        return await quota.ReadAsync(me, ct) is { } dto ? OkResponse(dto) : UnauthorizedResponse();
    }

    private static async Task<IResult> WriteAsync(ClaimsPrincipal principal, IRateLimitService limiter, HttpContext http, Func<Guid, Task<IResult>> action)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;
        return await BuddyHttp.ActionLimitAsync(limiter, http, FriendRateLimitKeys.Write(me), () => action(me));
    }
}
