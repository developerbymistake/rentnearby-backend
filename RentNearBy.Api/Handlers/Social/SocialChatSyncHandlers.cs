using System.Security.Claims;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Social;

// GET /social/chat/sync?since=<cursor>: the durable "what changed" read behind every lost or late hub hint. Own counter, so list
// refreshes and gap fills never starve it (and it never starves them).
public static class SocialChatSyncHandlers
{
    public static async Task<IResult> Sync(string? since, ClaimsPrincipal principal, ISocialChatSync sync, HttpContext http, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (!SocialChatSyncRules.IsWellFormed(since)) return BuddyHttp.BadCursor();
        if (await SocialHttp.ReadLimitAsync(http, OutingRateLimits.ChatSyncWindowKey(me, DateTime.UtcNow), OutingRateLimits.ChatSyncPerMinute) is { } denied)
            return denied;
        return OkResponse(await sync.SyncAsync(me, since, ct));
    }
}
