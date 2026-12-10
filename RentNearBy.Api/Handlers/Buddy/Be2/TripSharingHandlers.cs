using RentNearBy.Core.Interfaces.Face;
using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Api.Handlers.Trips;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be2;
using RentNearBy.Infrastructure.Services.Requests;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Buddy.Be2;

// Members, banned list, invites, the requests inbox and chat mute of plans and events. Thin: caller, limit, cursor, call the
// service, map the result. Every array GET is keyset with limit 1..50 (default 30) and a signed cursor (bad = 400).
public static class TripSharingHandlers
{
    // ------------------------------------------------------------------ members

    public static Task<IResult> Members(Guid id, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        [FromServices] TripMemberService service, CancellationToken ct, string? cursor = null, int? limit = null)
    {
        if (!TryCursor(cursor, out var key)) return Task.FromResult(BuddyHttp.BadCursor());
        return SocialHttp.ReadAsync(principal, limiter, http, async me => SocialHttp.From(await service.MembersAsync(id, me, key, Take(limit), ct)));
    }

    // Remove = ban (also on a locked outing: the owner frees seats).
    public static Task<IResult> Remove(Guid id, Guid userId, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        ApplicationDbContext db, [FromServices] TripMemberService service, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Write(Caller(principal)), false,
            async me => TripJoinHandlers.WithRetryAfter(http, await service.RemoveAsync(id, me, userId, ct)), ct);

    public static Task<IResult> Banned(Guid id, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        [FromServices] TripMemberService service, CancellationToken ct, string? cursor = null, int? limit = null)
    {
        if (!TryCursor(cursor, out var key)) return Task.FromResult(BuddyHttp.BadCursor());
        return SocialHttp.ReadAsync(principal, limiter, http, async me => SocialHttp.From(await service.BannedAsync(id, me, key, Take(limit), ct)));
    }

    public static Task<IResult> Unban(Guid id, Guid userId, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        ApplicationDbContext db, [FromServices] TripMemberService service, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Write(Caller(principal)), false,
            async me => SocialHttp.From(await service.UnbanAsync(id, me, userId, ct)), ct);

    public static Task<IResult> Leave(Guid id, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        ApplicationDbContext db, [FromServices] TripMemberService service, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Write(Caller(principal)), false,
            async me => TripJoinHandlers.WithRetryAfter(http, await service.LeaveAsync(id, me, ct)), ct);

    public static Task<IResult> ExpenseCount(Guid id, Guid userId, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        [FromServices] TripMemberService service, CancellationToken ct)
        => SocialHttp.ReadAsync(principal, limiter, http, async me => SocialHttp.From(await service.ExpenseCountAsync(id, me, userId, ct)));

    // ------------------------------------------------------------------ invites

    // Friends of the owner only; q = name prefix.
    public static Task<IResult> InviteCandidates(Guid id, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        [FromServices] TripInviteService service, CancellationToken ct, string? q = null, string? cursor = null, int? limit = null)
    {
        if (!TryCursor(cursor, out var key)) return Task.FromResult(BuddyHttp.BadCursor());
        if (q is { Length: > 40 }) return Task.FromResult(BadRequestResponse("Search is too long."));
        return SocialHttp.ReadAsync(principal, limiter, http,
            async me => SocialHttp.From(await service.CandidatesAsync(me, id, q, key, Take(limit), ct)));
    }

    public static async Task<IResult> Invite(Guid id, TripInviteRequest request, ClaimsPrincipal principal, HttpContext http,
        IRateLimitService limiter, ApplicationDbContext db, IValidator<TripInviteRequest> validator, [FromServices] TripInviteService service,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return SocialHttp.Invalid(validation);
        return await SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Invite(Caller(principal)), false,
            async me => TripJoinHandlers.WithRetryAfter(http, await service.InviteAsync(id, me, request.UserIds, ct)), ct);
    }

    public static Task<IResult> CancelInvite(Guid id, Guid userId, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        ApplicationDbContext db, [FromServices] TripInviteService service, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Write(Caller(principal)), false,
            async me => SocialHttp.From(await service.CancelAsync(id, me, userId, ct)), ct);

    // The invitee's own invite (InviteDto); anything else 404.
    public static Task<IResult> GetInvite(Guid memberId, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        [FromServices] TripInviteService service, CancellationToken ct)
        => SocialHttp.ReadAsync(principal, limiter, http, async me => SocialHttp.From(await service.GetAsync(memberId, me, ct)));

    public static Task<IResult> AcceptInvite(Guid memberId, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        ApplicationDbContext db, [FromServices] TripInviteService service, IFaceFlags faceFlags, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Write(Caller(principal)), false,
            async me =>
            {
                // Accepting an invite is a join: same photo check gate as a join request.
                if (await faceFlags.GateEnabledAsync() && await SocialSql.GuardAsync(db, me, touchesOther: true, ct, requireFace: true) is { } fail)
                    return SocialHttp.Error(fail.Type, fail.Data);
                return TripJoinHandlers.WithRetryAfter(http, await service.AcceptAsync(memberId, me, ct));
            }, ct);

    public static Task<IResult> DeclineInvite(Guid memberId, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        ApplicationDbContext db, [FromServices] TripInviteService service, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, OutingRateLimits.Write(Caller(principal)), false,
            async me => SocialHttp.From(await service.DeclineAsync(memberId, me, ct)), ct);

    // ------------------------------------------------------------------ requests inbox and chat mute

    // GET /requests/inbox: friend, join and invite rows waiting for the caller, newest first.
    public static Task<IResult> Inbox(ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter,
        [FromServices] RequestsInboxReader reader, CancellationToken ct, string? cursor = null, int? limit = null)
    {
        if (!TryCursor(cursor, out var key)) return Task.FromResult(BuddyHttp.BadCursor());
        return SocialHttp.ReadAsync(principal, limiter, http, async me => OkResponse(await reader.PageAsync(me, key, Take(limit), ct)));
    }

    // PUT /social/chat/rooms/{roomId}/mute {muted}.
    public static Task<IResult> ChatMute(Guid roomId, ChatMuteRequest body, ClaimsPrincipal principal, HttpContext http,
        IRateLimitService limiter, ApplicationDbContext db, SocialChatService chat, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, SocialRateLimits.ChatMute(Caller(principal)), false,
            async me => SocialHttp.From(await chat.SetMuteAsync(me, roomId, body.Muted, ct)), ct);

    // ------------------------------------------------------------------ helpers

    public static bool TryCursor(string? cursor, out (DateTime At, Guid Id, int Depth)? key)
    {
        key = null;
        if (string.IsNullOrEmpty(cursor)) return true;
        if (!KeysetCursor.TryRead(cursor, out var at, out var id, out var depth)) return false;
        key = (at, id, depth);
        return true;
    }

    public static int Take(int? limit) => Math.Clamp(limit ?? OutingLimits.PeoplePage, 1, OutingLimits.PageMax);

    private static Guid Caller(ClaimsPrincipal principal) => BuddyHttp.TryCaller(principal, out var me) ? me : Guid.Empty;
}
