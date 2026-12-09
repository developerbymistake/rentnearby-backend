using RentNearBy.Core.Models.Buddy;
using Microsoft.AspNetCore.SignalR;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class OfficialChatAdminHandlers
{
    public const string BodyMessage = "Write a message of 1 to 500 characters.";
    public const string LinkMessage = "The link must be a full https address of at most 300 characters.";
    public const string DuplicateMessage = "This message was just sent.";
    public const string WelcomeMessage = "The welcome message can be edited, not deleted.";

    public static Task<IResult> Send(
        OfficialChatSendRequest request, HttpContext http, ApplicationDbContext db, OfficialChatService chat, IOutboxWriter outbox,
        IHubContext<ChatHub> hub, IRateLimitService limiter, ILoggerFactory loggers, CancellationToken ct)
    {
        if (OfficialChatRules.CleanBody(request.Body) is not { } body) return Task.FromResult(BadRequestResponse(BodyMessage));
        if (!OfficialChatRules.TryCleanLink(request.LinkUrl, out var link)) return Task.FromResult(BadRequestResponse(LinkMessage));
        if (AdminActionLog.AdminId(http.User) is not { } admin) return Task.FromResult(UnauthorizedResponse());
        return SendLimitedAsync(request, body, link, admin, http, db, chat, outbox, hub, limiter, loggers, ct);
    }

    // A repeat is refused before the hourly slot is taken (the check inside the transaction stays the one that decides a race).
    private static async Task<IResult> SendLimitedAsync(
        OfficialChatSendRequest request, string body, string? link, Guid admin, HttpContext http, ApplicationDbContext db, OfficialChatService chat,
        IOutboxWriter outbox, IHubContext<ChatHub> hub, IRateLimitService limiter, ILoggerFactory loggers, CancellationToken ct)
    {
        if (await chat.IsRecentDuplicateAsync(body, link, admin, ct)) return ConflictResponse(DuplicateMessage);
        return await BuddyHttp.ActionLimitAsync(limiter, http, OfficialChatRules.AdminSend(admin), async () =>
        {
            Guid id;
            long seq;
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                if (await chat.IsRecentDuplicateAsync(body, link, admin, ct)) return ConflictResponse(DuplicateMessage);
                await chat.EnsureWelcomeAsync(ct);
                // PushSent starts false and is set only after the push pages are staged, so it states a fact.
                (id, seq) = await chat.InsertAsync(body, link, admin, false, ct);
                await AdminActionLog.AuditAsync(http, db, AdminAuditActions.OfficialChatSend, AdminAuditActions.TargetOfficialChat, id, body, ct);
                await tx.CommitAsync(ct);
            }
            ChatUnreadCache.InvalidateAll();
            await NudgeAsync(hub, loggers, seq);
            if (request.PushEnabled) await StagePushAsync(db, chat, outbox, loggers, id);
            return OkResponse(new { id, seq });
        });
    }

    private static async Task StagePushAsync(ApplicationDbContext db, OfficialChatService chat, IOutboxWriter outbox, ILoggerFactory loggers, Guid id)
    {
        try
        {
            var pages = await PushFanOut.StageOfficialChatAsync(db, id, OfficialChatRules.PushTitle, OfficialChatRules.PushBody, CancellationToken.None);
            await chat.MarkPushSentAsync(id, CancellationToken.None);
            if (pages > 0) outbox.Wake();
        }
        catch (Exception ex)
        {
            loggers.CreateLogger("OfficialChat").LogWarning(ex, "Official chat push for {Id} was not staged; the message is stored", id);
        }
    }

    public static Task<IResult> Delete(
        Guid id, HttpContext http, ApplicationDbContext db, OfficialChatService chat, IHubContext<ChatHub> hub, ILoggerFactory loggers,
        IRateLimitService limiter, CancellationToken ct)
        => AdminActionLimitedAsync(http, limiter, OfficialChatRules.AdminDelete, () => DeleteAsync(id, http, db, chat, hub, loggers, ct));

    private static Task<IResult> AdminActionLimitedAsync(
        HttpContext http, IRateLimitService limiter, Func<Guid, BuddyRateLimit> limit, Func<Task<IResult>> action)
        => AdminActionLog.AdminId(http.User) is { } admin
            ? BuddyHttp.ActionLimitAsync(limiter, http, limit(admin), action)
            : Task.FromResult(UnauthorizedResponse());

    private static async Task<IResult> DeleteAsync(
        Guid id, HttpContext http, ApplicationDbContext db, OfficialChatService chat, IHubContext<ChatHub> hub, ILoggerFactory loggers,
        CancellationToken ct)
    {
        OfficialChatService.DeleteOutcome outcome;
        long seq;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            (outcome, seq) = await chat.DeleteAsync(id, ct);
            if (outcome == OfficialChatService.DeleteOutcome.Deleted)
                await AdminActionLog.AuditAsync(http, db, AdminAuditActions.OfficialChatDelete, AdminAuditActions.TargetOfficialChat, id, null, ct);
            await tx.CommitAsync(ct);
        }
        switch (outcome)
        {
            case OfficialChatService.DeleteOutcome.NotFound: return NotFoundResponse("Message not found");
            case OfficialChatService.DeleteOutcome.IsWelcome: return ConflictResponse(WelcomeMessage);
            case OfficialChatService.DeleteOutcome.Deleted: ChatUnreadCache.InvalidateAll(); await NudgeAsync(hub, loggers, seq); break;
        }
        return NoContentResponse();
    }

    public static async Task<IResult> History(
        OfficialChatService chat, CancellationToken ct, long? beforeSeq = null, int? limit = null)
        => OkResponse(await chat.HistoryAsync(beforeSeq,
            OfficialChatRules.ClampPage(limit, OfficialChatRules.AdminPageDefault, OfficialChatRules.AdminPageMax), ct));

    public static async Task<IResult> Welcome(OfficialChatService chat, CancellationToken ct)
        => await chat.CurrentWelcomeAsync(ct) is { } welcome ? OkResponse(welcome) : NotFoundResponse("Welcome message not found");

    public static Task<IResult> EditWelcome(
        OfficialChatWelcomeRequest request, HttpContext http, ApplicationDbContext db, OfficialChatService chat, IRateLimitService limiter,
        CancellationToken ct)
        => OfficialChatRules.CleanBody(request.Body) is not { } body
            ? Task.FromResult(BadRequestResponse(BodyMessage))
            : AdminActionLimitedAsync(http, limiter, OfficialChatRules.AdminWelcomeEdit, () => EditWelcomeAsync(body, http, db, chat, ct));

    private static async Task<IResult> EditWelcomeAsync(string body, HttpContext http, ApplicationDbContext db, OfficialChatService chat, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var id = await chat.EditWelcomeAsync(body, ct);
        await AdminActionLog.AuditAsync(http, db, AdminAuditActions.OfficialChatWelcomeEdit, AdminAuditActions.TargetOfficialChat, id, body, ct);
        await tx.CommitAsync(ct);
        return NoContentResponse();
    }

    internal static async Task NudgeAsync(IHubContext<ChatHub> hub, ILoggerFactory loggers, long seq)
    {
        try
        {
            await hub.Clients.Group(OfficialChatRules.HubGroup).SendAsync(OfficialChatRules.HubEvent, new { seq });
        }
        catch (Exception ex)
        {
            loggers.CreateLogger("OfficialChat").LogWarning(ex, "Official chat nudge {Seq} failed; the message is stored", seq);
        }
    }
}
