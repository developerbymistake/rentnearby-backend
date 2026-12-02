using System.Security.Claims;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Social;

// GET /social/profile-views?cursor (frames PV1 / PV2). A free caller gets times only; the blur is the absence of data.
public static class ProfileViewHandlers
{
    public static Task<IResult> List(
        ClaimsPrincipal principal, ProfileViewReader reader, IRateLimitService limiter, HttpContext http, CancellationToken ct, string? cursor = null)
        => SocialHttp.ReadAsync(principal, limiter, http, async me =>
        {
            if (!BuddyHttp.TryKeyset(cursor, out var key)) return BuddyHttp.BadCursor();
            return OkResponse(await reader.ReadAsync(me, key, ct));
        });
}
