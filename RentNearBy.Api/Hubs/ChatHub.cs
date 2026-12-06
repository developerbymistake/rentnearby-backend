using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Api.Middleware;
using RentNearBy.Api.Services;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities.TaxiRequests;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Api.Hubs;

// The ONE socket of a signed-in user. It carries the chat events, the banner events (district_{id}, joined with
// JoinDistrict) and the notification events (user_{id}, the taxi request groups), all with their existing names.
// Social chat (contract 3): seekers also join dm_{userId}; DmSend / DmRead are guarded by SocialHubFilter and every gate
// (membership, lock, hidden, hold, outing state) is a predicate of the statement behind ISocialChatService.
[Authorize]
public class ChatHub(HubConnectionRegistry registry, EdgeMetrics? metrics = null) : Hub
{
    public override async Task OnConnectedAsync()
    {
        // Always joins the caller's own group — this is what lets the Chats-tab
        // unread badge and "new message" notifications update live even when no
        // specific conversation thread is open (e.g. while browsing listings).
        if (UsersHandlers.TryGetUserId(Context.User!, out var userId))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, HubGroups.User(userId));
            foreach (var oldest in registry.AddOrEvict(userId, Context)) // batch-loop: only the connections above the per-user cap
            {
                metrics?.HubEvicted();
                await TellEvictedAsync(oldest.ConnectionId);
                oldest.Abort();
            }
            if (SeekerGate.IsSeeker(Context.User!))
                await Groups.AddToGroupAsync(Context.ConnectionId, SocialHubEventNames.Group(userId));
        }

        await base.OnConnectedAsync();
    }

    // The app backs off instead of reconnecting at once into another eviction.
    private async Task TellEvictedAsync(string connectionId)
    {
        if (Clients is null) return;
        try
        {
            await Clients.Client(connectionId).SendAsync(HubConnectionRegistry.EvictedEvent, new { reason = "too_many_connections" });
        }
        catch (Exception)
        {
            // The socket may already be gone; it is aborted next either way.
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (UsersHandlers.TryGetUserId(Context.User!, out var userId))
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, HubGroups.User(userId));
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, SocialHubEventNames.Group(userId));
            registry.Remove(userId, Context.ConnectionId);
        }

        await base.OnDisconnectedAsync(exception);
    }

    // Social 1-to-1 / trip chat send (REST twin: POST /social/chat/rooms/{roomId}/messages). The guard, permit and refusal
    // mapping are SocialSendGuard, the same code as the REST twin. db is injected by SignalR.
    public async Task<DmSendResultDto> DmSend(string roomId, string clientMessageId, string text, ISocialChatService chat, IRateLimitService limiter,
        ApplicationDbContext? db = null)
    {
        if (!UsersHandlers.TryGetUserId(Context.User!, out var me)) return Fail(SocialErrorTypes.RoomNotFound);
        if (!Guid.TryParse(roomId, out var room)) return Fail(SocialErrorTypes.RoomNotFound);
        if (!Guid.TryParse(clientMessageId, out var client) || client == Guid.Empty) return Fail(SocialErrorTypes.RoomNotFound);
        var (permit, denied) = await SocialSendGuard.TakePermitAsync(limiter, SocialRateLimits.ChatSend(me), me, client);
        if (denied is not null) return denied.ToHub();
        SendRefusal? refused;
        try
        {
            refused = await SocialSendGuard.PreflightAsync(db, me, Context.ConnectionAborted);
        }
        catch
        {
            await permit!.GiveBackAsync();
            throw;
        }
        if (refused is not null)
        {
            await permit!.GiveBackAsync();
            return refused.ToHub();
        }
        BuddyResult<ChatMessageDto> result;
        try
        {
            result = await SocialSendGuard.SendAsync(permit!,
                () => chat.SendAsync(me, room, client, text ?? string.Empty, Context.ConnectionAborted), ct: Context.ConnectionAborted);
        }
        catch (Exception ex) when (LockTimeoutMiddleware.IsLockTimeout(ex))
        {
            metrics?.LockTimedOut();
            return Fail(SocialErrorTypes.TooManyRequests);
        }
        if (result.Ok) return new DmSendResultDto { Ok = true, Message = result.Value };
        if (SocialRateLimits.ChatSendGivesBack(result.ErrorType!)) await permit!.GiveBackAsync();
        return new SendRefusal(result.ErrorType!, result.ErrorData).ToHub();
    }

    // Never silent: a mark that was not stored answers throttled + retryAfterMs, the client keeps its highest seq and retries.
    public async Task<DmReadResultDto> DmRead(string roomId, long seq, ISocialChatService chat, IRateLimitService limiter)
    {
        if (!UsersHandlers.TryGetUserId(Context.User!, out var me) || !Guid.TryParse(roomId, out var room))
            return new DmReadResultDto { Ok = false, Seq = seq };
        var (taken, lease) = await SocialSendGuard.TakeReadAsync(limiter, me, room);
        if (taken is not null)
        {
            ChatMetrics.ReadLimited();
            return new DmReadResultDto { Ok = false, Seq = seq, Throttled = true, RetryAfterMs = SocialSendGuard.RetryAfterMs(taken.RetryAfter) };
        }
        try
        {
            var result = await chat.ReadAsync(me, room, seq, Context.ConnectionAborted);
            return new DmReadResultDto { Ok = result.Ok, Seq = seq };
        }
        catch (Exception ex) when (LockTimeoutMiddleware.IsLockTimeout(ex))
        {
            metrics?.LockTimedOut();
            return new DmReadResultDto
            {
                Ok = false, Seq = seq, Throttled = true,
                RetryAfterMs = OutingRateLimits.LockTimeoutRetryAfterSeconds * 1000,
            };
        }
        catch
        {
            await lease.ReleaseAllAsync();
            throw;
        }
    }

    private static DmSendResultDto Fail(string type, object? data = null)
        => new() { Ok = false, Type = type, Message = SocialErrorTypes.MessageOf(type), Data = data };

    // Verifies the caller actually owns this conversation (renter or owner) before adding them to
    // its broadcast group.
    public async Task JoinConversation(string conversationId, IUnitOfWork unitOfWork, IRateLimitService limiter)
    {
        if (!UsersHandlers.TryGetUserId(Context.User!, out var userId)) return;
        if (!Guid.TryParse(conversationId, out var id)) return;
        if (!await HubGroups.ReadAllowedAsync(limiter, userId)) return;

        var conversation = await unitOfWork.Conversations.GetByIdAsync(id);
        if (conversation == null || (conversation.RenterId != userId && conversation.OwnerId != userId)) return;

        await Groups.AddToGroupAsync(Context.ConnectionId, $"conversation_{conversationId}");
    }

    public async Task LeaveConversation(string conversationId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"conversation_{conversationId}");
    }

    // Banner events of one district (was the districtId query string of the banner socket).
    public Task JoinDistrict(string districtId) => HubGroups.JoinDistrictAsync(Context, Groups, districtId);

    // Live hints of one outing (scopes page, places): only its owner or a joined member, decided by IOutingAccess.
    public async Task<bool> WatchOuting(string tripId, IOutingAccess access, IRateLimitService limiter)
    {
        if (!UsersHandlers.TryGetUserId(Context.User!, out var me) || !SeekerGate.IsSeeker(Context.User!)) return false;
        return await HubGroups.WatchOutingAsync(Context, Groups, me, tripId, access, limiter, Context.ConnectionAborted);
    }

    public Task UnwatchOuting(string tripId) => HubGroups.UnwatchOutingAsync(Context, Groups, tripId);

    // Taxi request Status hints (was on the notification socket): a seeker caller and ownership are the rules.
    public async Task SubscribeTaxiRequest(string requestId, ApplicationDbContext db, IRateLimitService limiter)
    {
        if (!Guid.TryParse(requestId, out var id) || !UsersHandlers.TryGetUserId(Context.User!, out var userId)) return;
        if (!SeekerGate.IsSeeker(Context.User!)) return;
        if (!await HubGroups.ReadAllowedAsync(limiter, userId)) return;
        var aborted = Context.ConnectionAborted;
        await TaxiRequestSubscriptions.JoinIfTravellerAsync(Groups, Context.ConnectionId, userId, id,
            () => db.Set<TaxiRequest>().AsNoTracking().Where(r => r.Id == id).Select(r => (Guid?)r.TravellerUserId).FirstOrDefaultAsync(aborted));
    }

    public Task UnsubscribeTaxiRequest(string requestId)
        => Guid.TryParse(requestId, out var id)
            ? Groups.RemoveFromGroupAsync(Context.ConnectionId, TaxiRequestRoutes.HubGroup(id))
            : Task.CompletedTask;
}
