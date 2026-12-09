using System.Security.Claims;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Social;

public static class OfficialChatHandlers
{
    public static Task<IResult> Messages(
        ClaimsPrincipal principal, OfficialChatService chat, IRateLimitService limiter, HttpContext http, CancellationToken ct,
        long? beforeSeq = null, long? afterSeq = null, int? limit = null)
    {
        async Task<IResult> Page(Guid me)
            => OkResponse(await chat.PageAsync(me, beforeSeq, afterSeq, OfficialChatRules.ClampPage(limit, OfficialChatRules.PageDefault, OfficialChatRules.PageMax), ct));
        return afterSeq is null
            ? SocialHttp.ReadAsync(principal, limiter, http, Page)
            : SocialHttp.CatchupReadAsync(principal, http, Page);
    }

    public static Task<IResult> Read(
        OfficialChatReadRequest request, ClaimsPrincipal principal, OfficialChatService chat, SocialAfterCommit afterCommit,
        ApplicationDbContext db, IRateLimitService limiter, HttpContext http, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, SocialRateLimits.OfficialChatRead(ProfileHandlers.BuddyCaller(principal)), false,
            async me =>
            {
                afterCommit.Clear();
                await chat.MarkReadAsync(me, request.Seq, ct);
                ChatUnreadCache.Invalidate(me);
                afterCommit.UnreadFor([me]);
                await afterCommit.FlushAsync(CancellationToken.None);
                return OkResponse(await SocialChatService.UnreadAsync(db, me, CancellationToken.None));
            }, ct);

    public static Task<IResult> Mute(
        OfficialChatMuteRequest request, ClaimsPrincipal principal, OfficialChatService chat, ApplicationDbContext db,
        IRateLimitService limiter, HttpContext http, CancellationToken ct)
        => SocialHttp.WriteAsync(principal, db, limiter, http, SocialRateLimits.OfficialChatMute(ProfileHandlers.BuddyCaller(principal)), false,
            async me =>
            {
                await chat.SetMutedAsync(me, request.Muted, ct);
                return NoContentResponse();
            }, ct);
}
