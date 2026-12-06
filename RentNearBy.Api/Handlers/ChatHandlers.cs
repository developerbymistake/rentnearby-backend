using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Buddy.Be1;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Data;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class ChatHandlers
{
    // ── Block ────────────────────────────────────────────────────────────────

    public static async Task<IResult> BlockUser(
        Guid userId, ClaimsPrincipal principal, IUserBlockService blocks, IHubContext<ChatHub> hubContext)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();
        if (callerId == userId) return BadRequestResponse("You can't block yourself");

        var outcome = await blocks.BlockAsync(callerId, userId);
        if (outcome.Result == BlockResult.TooManyBlocks)
            return ConflictResponse(BuddyErrorTypes.MessageOf(BuddyErrorTypes.TooManyBlocks), BuddyErrorTypes.TooManyBlocks);
        await UserBlockHandlers.PushConversationStatusAsync(hubContext, outcome.FlippedConversationIds, "Blocked", userId, callerId);
        return NoContentResponse();
    }

    public static async Task<IResult> UnblockUser(
        Guid userId, ClaimsPrincipal principal, IUserBlockService blocks, IHubContext<ChatHub> hubContext)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();
        if (callerId == userId) return BadRequestResponse("You can't unblock yourself");

        var outcome = await blocks.UnblockAsync(callerId, userId);
        await UserBlockHandlers.PushConversationStatusAsync(hubContext, outcome.FlippedConversationIds, "Active", userId, null);
        return NoContentResponse();
    }


    // Returns null if payloadJson isn't a parseable JSON object.
    internal static string? TrySetJsonField(string payloadJson, string key, JsonNode? value)
    {
        try
        {
            var obj = JsonNode.Parse(payloadJson)?.AsObject();
            if (obj == null) return null;
            obj[key] = value;
            return obj.ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }


    // Mirrors an enquiry card message to the conversation group: MessageReceived/MessageUpdated, plus UnreadCountChanged to the recipient for a new one.
    internal static async Task BroadcastMessageAsync(IHubContext<ChatHub> hubContext, Conversation conversation, Message message, bool isNewMessage, int recipientUnreadCount = 0)
    {
        // recipient's client compares SenderId against its own userId itself
        var dto = message.ToDto(isMine: false);
        var eventName = isNewMessage ? "MessageReceived" : "MessageUpdated";
        await hubContext.Clients.Group($"conversation_{conversation.Id}").SendAsync(eventName, dto);

        if (!isNewMessage) return;

        var recipientId = message.SenderId == conversation.RenterId ? conversation.OwnerId : conversation.RenterId;
        await hubContext.Clients.Group($"user_{recipientId}")
            .SendAsync("UnreadCountChanged", new { conversationId = conversation.Id, unreadCount = recipientUnreadCount });
    }

    // Lazily reconciles a conversation's Status against its underlying listing's
    // current lifecycle state — cheaper than hooking every existing delete/deactivate
    // handler in StayHandlers, and keeps this feature's file footprint isolated from them.
    internal static async Task RefreshListingLifecycleStatusAsync(Conversation conversation, ApplicationDbContext db, IUnitOfWork unitOfWork)
    {
        if (conversation.Status is "Blocked") return; // block always wins, never auto-reconciled away

        var l = await db.StayListings.Where(x => x.Id == conversation.ListingId)
            .Select(x => new { x.IsDeleted, IsActive = x.Status == StayStatuses.Approved && x.AcceptingGuests }).FirstOrDefaultAsync();
        bool? isDeleted = l?.IsDeleted;
        bool? isActive = l?.IsActive;

        var desired = ComputeLifecycleStatus(isDeleted, isActive);
        if (conversation.Status != desired)
        {
            conversation.Status = desired;
            await unitOfWork.Conversations.UpdateAsync(conversation);
        }
    }

    // Pure rule, no I/O; callers exclude "Blocked" conversations first.
    internal static string ComputeLifecycleStatus(bool? isDeleted, bool? isActive) =>
        isDeleted is null or true ? "ListingRemoved" : isActive == false ? "ListingInactive" : "Active";
}
