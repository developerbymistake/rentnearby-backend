using System.Security.Claims;
using Mapster;
using RentNearBy.Api.Extensions;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

// Consumer-facing notification inbox — separate from NotificationHandlers.cs, which only owns
// FCM device-token register/unregister. Every method here resolves the caller from their own JWT
// via UsersHandlers.TryGetUserId — never a client-supplied user id. An account that is no longer a seeker does not see
// the traveller types (TravellerOnly.NotificationTypes); the rows stay.
public static class NotificationInboxHandlers
{
    public static async Task<IResult> GetMyNotifications(
        ClaimsPrincipal principal, IUnitOfWork unitOfWork, int page = 1, int pageSize = 20, string? cursor = null)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        if (pageSize < 1 || pageSize > 50) pageSize = 20;
        if (page < 1) page = 1;

        // cursor = keyset (new apps); page > 1 without a cursor = the old app's page paging.
        DateTime? afterAt = null;
        Guid? afterId = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!KeysetCursor.TryDecode(cursor, out var at, out var id)) return BadRequestResponse("Invalid cursor");
            afterAt = at;
            afterId = id;
        }
        var seeker = SeekerGate.IsSeeker(principal);
        var (items, hasMore) = afterAt == null && page > 1
            ? await unitOfWork.Notifications.GetPagedForUserAsync(userId, seeker, page, pageSize)
            : await unitOfWork.Notifications.GetForUserAfterCursorAsync(userId, seeker, afterAt, afterId, pageSize);
        var nextCursor = KeysetCursor.EncodeLast(items, hasMore, i => i.Notification.CreatedAt, i => i.Notification.Id);
        var dtos = items.Select(i =>
        {
            var dto = i.Notification.Adapt<NotificationDto>();
            dto.IsRead = i.IsRead;
            return dto;
        });
        return OkResponse(new { items = dtos, hasMore, nextCursor });
    }

    // count = the old inbox as before; notices = unread UserNotices of the buddy feature; total = both (additive).
    public static async Task<IResult> GetUnreadCount(ClaimsPrincipal principal, IUnitOfWork unitOfWork, NoticeReader notices)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        var seeker = SeekerGate.IsSeeker(principal);
        var count = await unitOfWork.Notifications.GetUnreadCountAsync(userId, seeker);
        var noticeCount = await notices.UnreadCountAsync(userId, seeker);
        return OkResponse(new { count, notices = noticeCount, total = count + noticeCount });
    }

    // Always OkResponse regardless of rows-affected — a wrong/foreign/nonexistent id is
    // indistinguishable from an already-read one, so the endpoint can never leak whether a given
    // notification id exists or belongs to someone else.
    public static async Task<IResult> MarkNotificationRead(Guid id, ClaimsPrincipal principal, IUnitOfWork unitOfWork)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        await unitOfWork.Notifications.MarkReadAsync(id, userId);
        return OkResponse(new { message = "Marked read" });
    }

    // Clear all of the old inbox: the caller's own targeted rows in one DELETE. The stored notices have DELETE /notices.
    public static async Task<IResult> ClearNotifications(
        ClaimsPrincipal principal, IUnitOfWork unitOfWork, IRateLimitService limiter, HttpContext http)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        if (await Buddy.BuddyHttp.ReadLimitAsync(limiter, http, Core.Models.Buddy.BuddyRateLimitKeys.NoticeClear(userId)) is { } limited) return limited;
        var cleared = await unitOfWork.Notifications.ClearForUserAsync(userId, SeekerGate.IsSeeker(principal));
        return OkResponse(new { cleared });
    }

    // Clear All of the whole list (the traveller "All" tab): the old inbox and the stored notices in ONE transaction, one bulk
    // DELETE per store. Both are gone or neither is, so the app never has to restore rows after a half failure.
    public static async Task<IResult> ClearEverything(
        ClaimsPrincipal principal, IUnitOfWork unitOfWork, NoticeReader notices, IRateLimitService limiter, HttpContext http, CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        var seeker = SeekerGate.IsSeeker(principal);
        var kinds = NoticeReader.ClearKinds(seeker, seeker ? Core.Models.Outings.NoticeTabs.All : null)!;
        if (await Buddy.BuddyHttp.ReadLimitAsync(limiter, http, Core.Models.Buddy.BuddyRateLimitKeys.NoticeClear(userId)) is { } limited) return limited;
        await unitOfWork.BeginTransactionAsync();
        try
        {
            var inbox = await unitOfWork.Notifications.ClearForUserAsync(userId, seeker);
            var stored = await notices.ClearAsync(userId, kinds, unreadOnly: false, ct);
            await unitOfWork.CommitTransactionAsync();
            return OkResponse(new { cleared = inbox + stored, inbox, notices = stored });
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }
    }

    public static async Task<IResult> MarkAllNotificationsRead(ClaimsPrincipal principal, IUnitOfWork unitOfWork, NoticeReader notices)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId))
            return UnauthorizedResponse();

        var seeker = SeekerGate.IsSeeker(principal);
        await unitOfWork.Notifications.MarkAllReadAsync(userId, seeker);
        await notices.MarkAllReadAsync(userId, seeker);
        return OkResponse(new { message = "All marked read" });
    }
}
