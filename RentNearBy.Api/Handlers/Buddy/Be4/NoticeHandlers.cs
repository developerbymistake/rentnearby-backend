using System.Security.Claims;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Buddy.Be2;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Buddy.Be4;

// N1, N2: the stored notices (UserNotices). Limit notice:read 120 per minute. With ?tab=all|requests|plans (seekers): the
// traveller tabs (NoticeRowDto, signed keyset); without tab: the owner roles' list as before.
public static class NoticeHandlers
{
    public static async Task<IResult> List(
        ClaimsPrincipal principal, NoticeReader reader, IRateLimitService limiter, HttpContext http, CancellationToken ct,
        string? cursor = null, int? limit = null, string? tab = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var userId)) return UnauthorizedResponse();
        if (await BuddyHttp.ReadLimitAsync(limiter, http, BuddyRateLimitKeys.NoticeRead(userId)) is { } limited) return limited;
        var take = BuddyHttp.ClampLimit(limit, BuddyLimits.NoticesPageDefault, BuddyLimits.NoticesPageMax);
        if (tab is not null)
        {
            if (!SeekerGate.IsSeeker(principal)) return Social.SocialHttp.Error(Core.Models.Social.SocialErrorTypes.SeekerOnly);
            if (NoticeReader.KindsOfTab(tab) is null) return BadRequestResponse("tab must be all, requests or plans");
            if (!TripSharingHandlers.TryCursor(cursor, out var signed)) return BuddyHttp.BadCursor();
            return OkResponse(await reader.TabPageAsync(userId, tab, signed, take, ct));
        }
        if (!BuddyHttp.TryKeyset(cursor, out var after)) return BuddyHttp.BadCursor();
        return OkResponse(await reader.PageAsync(userId, SeekerGate.IsSeeker(principal), after, take, ct));
    }

    // Clear all: the caller's own notices of his list, or of one traveller tab (?tab=all|requests|plans); ?unread=true keeps
    // the read ones. One DELETE statement. Limit notice:clear 10 per minute.
    public static async Task<IResult> Clear(
        ClaimsPrincipal principal, NoticeReader reader, IRateLimitService limiter, HttpContext http, CancellationToken ct,
        string? tab = null, bool unread = false)
    {
        if (!BuddyHttp.TryCaller(principal, out var userId)) return UnauthorizedResponse();
        var seeker = SeekerGate.IsSeeker(principal);
        if (tab is not null && !seeker) return Social.SocialHttp.Error(Core.Models.Social.SocialErrorTypes.SeekerOnly);
        if (NoticeReader.ClearKinds(seeker, tab) is not { } kinds) return BadRequestResponse("tab must be all, requests or plans");
        if (await BuddyHttp.ReadLimitAsync(limiter, http, BuddyRateLimitKeys.NoticeClear(userId)) is { } limited) return limited;
        return OkResponse(new { cleared = await reader.ClearAsync(userId, kinds, unread, ct) });
    }

    // Always the same answer: no existence oracle.
    public static async Task<IResult> MarkRead(
        Guid id, ClaimsPrincipal principal, NoticeReader reader, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var userId)) return UnauthorizedResponse();
        if (await BuddyHttp.ReadLimitAsync(limiter, http, BuddyRateLimitKeys.NoticeRead(userId)) is { } limited) return limited;
        await reader.MarkReadAsync(id, userId, ct);
        return OkResponse(new { message = "Marked read" });
    }
}
