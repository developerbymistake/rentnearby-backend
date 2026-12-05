using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.SignalR;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Infrastructure.Services.Buddy.Be1;
using RentNearBy.Infrastructure.Services.Friends;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Buddy.Be1;

// Block, unblock, my blocks, block context. The chat routes call the same IUserBlockService.
public static class UserBlockHandlers
{
    public const string Blocked = "Blocked";
    public const string Active = "Active";

    public static async Task<IResult> Block(
        Guid userId, BlockPersonRequest? request, IValidator<BlockPersonRequest> validator, ClaimsPrincipal principal,
        IUserBlockService blocks, UserReportService reports, IHubContext<ChatHub> hub, IRateLimitService limiter, HttpContext http,
        CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        request ??= new BlockPersonRequest();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return BuddyHttp.Invalid(validation);
        if (userId == me) return BuddyHttp.Error(BuddyErrorTypes.CannotBlockSelf);
        if (await RentNearBy.Api.Handlers.Social.SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;

        return await BuddyHttp.ActionLimitAsync(limiter, http, FriendRateLimitKeys.Block(me), async () =>
        {
            var reportCapped = false;
            if (request.AlsoReport is { } report)
            {
                var filed = await reports.ReportAsync(me, userId, report.ReasonId, report.Note, request.Context, ct);
                if (filed == ReportFiled.InvalidReason) return BuddyHttp.Error(BuddyErrorTypes.InvalidReason);
                reportCapped = filed == ReportFiled.Capped;
            }
            var outcome = await blocks.BlockAsync(me, userId, ct);
            if (outcome.Result == BlockResult.TooManyBlocks) return BuddyHttp.Error(BuddyErrorTypes.TooManyBlocks);
            await PushConversationStatusAsync(hub, outcome.FlippedConversationIds, Blocked, userId, me);
            if (!reportCapped) return NoContentResponse();
            // The block is done; only the report was refused by the daily cap.
            var wait = RentNearBy.Core.Models.RateLimitRetry.Of(await reports.DailyCapDataAsync(me, ct));
            return OkResponse(new { reportSent = false, retryAfterSeconds = wait });
        });
    }

    public static async Task<IResult> Unblock(
        Guid userId, ClaimsPrincipal principal, IUserBlockService blocks, IHubContext<ChatHub> hub, IRateLimitService limiter,
        HttpContext http, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (userId == me) return NoContentResponse();
        if (await RentNearBy.Api.Handlers.Social.SocialHttp.AttemptAsync(limiter, http, me) is { } tooMany) return tooMany;
        return await BuddyHttp.ActionLimitAsync(limiter, http, FriendRateLimitKeys.Block(me), async () =>
        {
            var outcome = await blocks.UnblockAsync(me, userId, ct);
            await PushConversationStatusAsync(hub, outcome.FlippedConversationIds, Active, userId, null);
            return NoContentResponse();
        });
    }

    public static async Task<IResult> MyBlocks(
        ClaimsPrincipal principal, FriendListService lists, IRateLimitService limiter, HttpContext http, CancellationToken ct,
        string? cursor = null, int? limit = null)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (!BuddyHttp.TryKeyset(cursor, out var key)) return BuddyHttp.BadCursor();
        if (await BuddyHttp.ReadLimitAsync(limiter, http, FriendRateLimitKeys.Read(me)) is { } denied) return denied;
        var take = BuddyHttp.ClampLimit(limit, BuddyLimits.BlocksPageMax, BuddyLimits.BlocksPageMax);
        return OkResponse(await lists.BlocksAsync(me, key, take, ct));
    }

    public static async Task<IResult> BlockContext(
        Guid userId, ClaimsPrincipal principal, FriendListService lists, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (await BuddyHttp.ReadLimitAsync(limiter, http, FriendRateLimitKeys.Read(me)) is { } denied) return denied;
        var context = await lists.BlockContextAsync(me, userId, ct);
        return context is null ? BuddyHttp.Error(RentNearBy.Core.Models.Friends.FriendErrorTypes.PersonNotFound) : OkResponse(context);
    }

    // Live status to the open thread and to the other person's chat list (same events as before; blockedByUserId on a block only).
    public static Task PushConversationStatusAsync(
        IHubContext<ChatHub> hub, IReadOnlyList<Guid> conversationIds, string status, Guid otherUserId, Guid? blockedByUserId)
    {
        if (conversationIds.Count == 0) return Task.CompletedTask;
        var sends = conversationIds.SelectMany(id =>
        {
            object payload = blockedByUserId is { } by
                ? new { conversationId = id, status, blockedByUserId = by }
                : new { conversationId = id, status };
            return new[]
            {
                hub.Clients.Group($"conversation_{id}").SendAsync("ConversationStatusChanged", payload),
                hub.Clients.Group($"user_{otherUserId}").SendAsync("ConversationStatusChanged", payload),
            };
        });
        return Task.WhenAll(sends);
    }
}
