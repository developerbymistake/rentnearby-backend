using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

public static class BroadcastHandlers
{
    public record BroadcastRequest(string Title, string Body);

    public const int TitleMax = 100, BodyMax = 1000;

    public static string? Validate(BroadcastRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Title)) return "Title is required";
        if (string.IsNullOrWhiteSpace(request.Body)) return "Body is required";
        if (request.Title.Trim().Length > TitleMax) return $"Title must be at most {TitleMax} characters";
        if (request.Body.Trim().Length > BodyMax) return $"Body must be at most {BodyMax} characters";
        return null;
    }

    // One statement: an inbox row for every user with a device token and one push row per page of them.
    public static async Task<IResult> SendBroadcast(
        BroadcastRequest request,
        ApplicationDbContext db,
        IOutboxWriter outbox,
        ILoggerFactory loggerFactory)
    {
        if (Validate(request) is { } error) return BadRequestResponse(error);

        var broadcastId = Guid.NewGuid();
        var count = await PushFanOut.StageBroadcastAsync(db, broadcastId, request.Title.Trim(), request.Body.Trim());
        outbox.Wake();

        loggerFactory.CreateLogger("Broadcast").LogInformation(
            "Broadcast {Broadcast} queued: users={Users}, pages={Pages}", broadcastId, count.Users, count.Pages);
        return OkResponse(new { queued = count.Pages, totalUsers = count.Users });
    }
}
