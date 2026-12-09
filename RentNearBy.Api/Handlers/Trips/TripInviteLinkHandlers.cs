using System.Security.Claims;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Outings.Invite;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Trips;

// The invite link of a friends or private outing (ARCH 5.11). The code is read only from POST bodies and never logged; the share
// URL carries it in the fragment (https://developerbymistake.tech/go/p#<code>). Config AppLinks:PublicBaseUrl sets the host.
public static class TripInviteLinkHandlers
{
    public const string BaseUrlKey = "AppLinks:PublicBaseUrl";

    // GET /trips/{id}/invite-link (owner).
    public static Task<IResult> Get(
        Guid id, ClaimsPrincipal principal, OutingInviteLinkService links, IConfiguration configuration, IRateLimitService limiter,
        HttpContext http, CancellationToken ct)
        => SocialHttp.ReadAsync(principal, limiter, http, async me => SocialHttp.From(await links.GetAsync(me, id, configuration[BaseUrlKey], ct)));

    // POST /trips/{id}/invite-link/rotate (owner): old links die at once.
    public static Task<IResult> Rotate(
        Guid id, ClaimsPrincipal principal, OutingInviteLinkService links, IConfiguration configuration, ApplicationDbContext db,
        IRateLimitService limiter, HttpContext http, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.LinkRotate(Caller(principal)), false,
            async me => SocialHttp.From(await links.RotateAsync(me, id, configuration[BaseUrlKey], ct)), ct);

    // POST /trips/invite-links/preview {code}: never joins; the code in the body, never in a URL.
    public static Task<IResult> Preview(
        InvitePreviewRequest body, ClaimsPrincipal principal, OutingInviteLinkService links, IRateLimitService limiter,
        HttpContext http, CancellationToken ct)
        => SocialHttp.ReadAsync(principal, limiter, http, async me => SocialHttp.From(await links.PreviewAsync(me, body.Code, ct)));

    // POST /trips/invite-links/redeem {code, clientRequestId}: 200 joined | 202 requested (gender-limited outing).
    public static async Task<IResult> Redeem(
        RedeemInviteRequest body, ClaimsPrincipal principal, OutingInviteLinkService links, ApplicationDbContext db,
        IRateLimitService limiter, IFaceFlags faceFlags, HttpContext http, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        // The non-refundable attempt permit first: a caller over outing:try costs no guard or account read.
        if (await SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;
        if (await SocialSql.GuardAsync(db, me, touchesOther: true, ct, requireFace: await faceFlags.GateEnabledAsync()) is { } fail) return SocialHttp.Error(fail.Type, fail.Data);
        var createdAt = await TripJoinHandlers.AccountCreatedAtAsync(db, me, ct);
        // New-account brake (ARCH 5.11): an account younger than 24 h cannot redeem; the 48 h returning brake rides the hold.
        var brakeEnds = DateTime.SpecifyKind(createdAt, DateTimeKind.Utc) + OutingLimits.NewAccountFor;
        var now = DateTime.UtcNow;
        if (brakeEnds > now)
            return SocialHttp.Error(Core.Models.Social.SocialErrorTypes.SocialOnHold,
                new { until = brakeEnds, retryAfterSeconds = Core.Models.RateLimitRetry.Seconds(brakeEnds, now) });
        return await SocialHttp.WriteWithIpAsync(limiter, http, me, createdAt, OutingRateLimits.LinkRedeem(me), OutingRateLimits.LinkRedeemIp,
            async () => TripJoinHandlers.Join(http, await links.RedeemAsync(me, body, ct)), attemptTaken: true);
    }

    private static Guid Caller(ClaimsPrincipal principal) => BuddyHttp.TryCaller(principal, out var me) ? me : Guid.Empty;
}
