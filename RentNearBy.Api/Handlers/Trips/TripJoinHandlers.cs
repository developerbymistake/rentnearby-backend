using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings.Join;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// Join requests of public outings and the one-tap join of a friend on a friends outing (ARCH J3). Thin: caller, limits,
// call the service, map the result. 202 {state:"requested"} for a request, 200 {state:"joined"} for a direct join.
public static class TripJoinHandlers
{
    public static async Task<IResult> Send(
        Guid id, JoinRequestBody body, ClaimsPrincipal principal, OutingJoinService joins, ApplicationDbContext db,
        IRateLimitService limiter, IFaceFlags faceFlags, HttpContext http, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        // The non-refundable attempt permit first: a caller over outing:try costs no guard or account read.
        if (await SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;
        if (await SocialSql.GuardAsync(db, me, touchesOther: true, ct, requireFace: await faceFlags.GateEnabledAsync()) is { } fail) return SocialHttp.Error(fail.Type, fail.Data);
        var createdAt = await AccountCreatedAtAsync(db, me, ct);
        return await SocialHttp.WriteWithIpAsync(limiter, http, me, createdAt, OutingRateLimits.JoinSend(me), OutingRateLimits.JoinSendIp,
            async () => Join(http, await joins.SendAsync(me, id, body, ct)), attemptTaken: true);
    }

    public static Task<IResult> CancelMine(
        Guid id, ClaimsPrincipal principal, OutingJoinService joins, ApplicationDbContext db, IRateLimitService limiter, HttpContext http,
        CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Write(Caller(principal)), false,
            async me =>
            {
                var result = await joins.CancelMineAsync(me, id, ct);
                return result.Ok ? SocialHttp.Empty() : SocialHttp.Error(result.ErrorType!, result.ErrorData);
            }, ct);

    // Owner: the Waiting requests, friends first, then oldest (at most 50: one page).
    public static Task<IResult> List(
        Guid id, ClaimsPrincipal principal, OutingJoinService joins, IRateLimitService limiter, HttpContext http, CancellationToken ct)
        => SocialHttp.ReadAsync(principal, limiter, http, async me => SocialHttp.From(await joins.ListAsync(me, id, ct)));

    public static Task<IResult> Accept(
        Guid requestId, ClaimsPrincipal principal, OutingJoinService joins, ApplicationDbContext db, IRateLimitService limiter,
        HttpContext http, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Write(Caller(principal)), false,
            async me => WithRetryAfter(http, await joins.AcceptAsync(me, requestId, ct)), ct);

    public static Task<IResult> Decline(
        Guid requestId, ClaimsPrincipal principal, OutingJoinService joins, ApplicationDbContext db, IRateLimitService limiter,
        HttpContext http, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Write(Caller(principal)), false,
            async me =>
            {
                var result = await joins.DeclineAsync(me, requestId, ct);
                return result.Ok ? SocialHttp.Empty() : SocialHttp.Error(result.ErrorType!, result.ErrorData);
            }, ct);

    // 202 for a request (requested), 200 for a direct join (joined).
    public static IResult Join(HttpContext http, BuddyResult<JoinResultDto> result)
    {
        if (!result.Ok) return WithRetryAfter(http, result);
        return result.Value!.State == OutingJoinStates.Requested
            ? Results.Json(new ApiResponse<JoinResultDto>
            {
                Data = result.Value, Status = "202", Code = StatusCodes.Status202Accepted, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            }, statusCode: StatusCodes.Status202Accepted)
            : OkResponse(result.Value);
    }

    // A lock wait past 1 s or a hot-outing gate: 429 with Retry-After 2 (never a 500). A cap names its own wait or none.
    public static IResult WithRetryAfter<T>(HttpContext http, BuddyResult<T> result)
    {
        if (result.Ok) return OkResponse(result.Value!);
        if (result.ErrorType == SocialErrorTypes.TooManyRequests)
            http.Response.Headers.RetryAfter = OutingRateLimits.LockTimeoutRetryAfterSeconds.ToString();
        SocialHttp.StampWait(http, result.ErrorData);
        return SocialHttp.Error(result.ErrorType!, result.ErrorData);
    }

    public static async Task<DateTime> AccountCreatedAtAsync(ApplicationDbContext db, Guid me, CancellationToken ct)
        => await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.CreatedAt).FirstOrDefaultAsync(ct);

    private static Guid Caller(ClaimsPrincipal principal) => BuddyHttp.TryCaller(principal, out var me) ? me : Guid.Empty;
}
