using System.Security.Claims;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Services.Social;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers.Social;

// POST chat telemetry from the app: counted into chat.client.*, never stored, never any message text.
public static class SocialChatTelemetryHandlers
{
    public const int MaxEvents = 100;
    public const int BatchesPerMinute = 6;
    public const long MaxValue = 3_600_000;

    public static readonly IReadOnlySet<string> AllowedNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "hub_state", "reconnect_ms", "gap_fill", "gap_fill_fail", "send_path", "send_failed", "ack_ms", "parse_fail", "read_retry",
    };

    private static readonly IReadOnlySet<string> KnownTags = new HashSet<string>(StringComparer.Ordinal)
    {
        "connected", "connecting", "reconnecting", "disconnected", "hub", "rest", "ws", "timeout", "offline", "server", "room", "list",
        "hub_down", "hub_error", "refused", "throttled", "rest_failed", "error", "network", "expired", "unknown",
    };

    // The app sends the signal under one of these tag keys; values are allow-listed, never free text.
    private static readonly string[] TagKeys = ["path", "why", "reason"];

    public static string SafeTag(IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null) return "other";
        foreach (var key in TagKeys)
            if (tags.TryGetValue(key, out var v) && KnownTags.Contains(v)) return v;
        return "other";
    }

    public static BuddyRateLimit Limit(Guid userId) => new($"chat:tel:{userId}", BatchesPerMinute, TimeSpan.FromMinutes(1));

    // Whole batch refused when any event is not on the allow-list or the batch is empty or over the cap.
    public static string? Validate(ChatTelemetryBatchDto? batch)
    {
        if (batch?.Events is not { Count: > 0 } events) return "Send at least one event.";
        if (events.Count > MaxEvents) return "Too many events in one batch.";
        foreach (var e in events)
            if (e is null || e.Name is null || !AllowedNames.Contains(e.Name)) return "Unknown event name.";
        return null;
    }

    public static async Task<IResult> Ingest(
        ChatTelemetryBatchDto body, ClaimsPrincipal principal, IRateLimitService limiter, HttpContext http, ILogger<ChatTelemetryLog> logger)
    {
        if (!BuddyHttp.TryCaller(principal, out var me)) return UnauthorizedResponse();
        if (Validate(body) is { } error) return BadRequestResponse(error);
        // The permit is spent even on success: telemetry is not a refundable write.
        if (await BuddyHttp.TakeAsync(new RateLimitPermits(limiter), http, Limit(me)) is { } denied) return denied;
        foreach (var e in body.Events!)
        {
            var value = e.Value is { } v ? Math.Clamp(v, 0, MaxValue) : (long?)null;
            var tag = SafeTag(e.Tags);
            ChatMetrics.Client(e.Name!, tag, value);
            if (e.ClientMessageId is { } cid)
                logger.LogInformation("chat.client.event {Name} {Tag} {Value} {ClientMessageId}", e.Name, tag, value, cid);
        }
        return OkResponse(new { accepted = body.Events!.Count });
    }
}

public sealed class ChatTelemetryLog;
