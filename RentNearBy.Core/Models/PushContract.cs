using System.Globalization;
using System.Text;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models.StayRing;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Core.Models;

// What one recipient's FCM message is made of: a data-only, high priority message with this data, TTL (null = FCM default)
// and collapse key. Shortened = the size cap cut the body or the title (the sender logs it).
public sealed record PushWire(IReadOnlyDictionary<string, string> Data, TimeSpan? TimeToLive, string? CollapseKey, bool Shortened);

// The one shape of every push of the user app (notify_fix PLAN 2.2). No notification block: the app draws.
public static class PushContract
{
    public const string TypeKey = "notification_type";
    public const string UidKey = "uid";
    public const string TitleKey = "title";
    public const string BodyKey = "body";
    public const string TagKey = "tag";
    public const string KeyKey = "key";
    // "1": show it even when nobody is signed in (the payload carries a token copy: role change, suspend).
    public const string KeepKey = "keep";
    public const string RouteKey = "action_route";
    public const string ArgsKey = "action_args_json";
    public const string CollapseFlagKey = "collapse";
    public const string ExpiresAtKey = "expiresAt";
    public const string SentAtKey = "sentAt";

    // FCM allows 4096 bytes of data.
    public const int MaxDataBytes = 3900;
    public const int RingMaxTtlSeconds = 300;
    public static readonly TimeSpan MaxTtl = TimeSpan.FromDays(28);

    private const string Ellipsis = "...";

    // type is the NotificationTypes value (not the wire value). userId is the recipient: for a fan-out page, each of UserIds.
    public static PushWire Build(OutboxPushPayload push, Guid userId, string type, DateTime utcNow)
    {
        var ring = RingPushTypes.IsRing(type);
        var ringEnd = RingPushTypes.IsRingEnd(type);
        var tag = string.IsNullOrEmpty(push.Tag) ? push.Key : push.Tag;

        var data = new Dictionary<string, string>();
        if (push.Data != null)
            foreach (var kv in push.Data)
                if (kv.Value != null) data[kv.Key] = kv.Value;

        data[TypeKey] = NotificationTypes.ToWireValue(type);
        data[UidKey] = userId.ToString("D");
        data.TryAdd(TitleKey, push.Title);
        data.TryAdd(BodyKey, push.Body);
        data[TagKey] = tag;

        // Ring and ring end data carry no key (ring contract 10).
        if (ring || ringEnd) data.Remove(KeyKey);
        else data[KeyKey] = push.Key;

        // The send time of this hop, so the app's clock offset is measured when the TTL starts.
        if (ring)
        {
            if (push.ExpiresAtUtc is { } expires) data[ExpiresAtKey] = TaxiRingPayload.Instant(expires);
            data[SentAtKey] = TaxiRingPayload.Instant(utcNow);
        }

        if (push.TargetTokens is { Count: > 0 }) data[KeepKey] = "1";
        else data.Remove(KeepKey);
        if (push.Route != null) data[RouteKey] = push.Route;
        if (push.ArgsJson != null) data[ArgsKey] = push.ArgsJson;

        var collapse = !ring && !ringEnd && data.GetValueOrDefault(CollapseFlagKey) == "1" ? tag : null;
        var shortened = Shrink(data);
        return new PushWire(data, TimeToLive(push, type, utcNow), collapse, shortened);
    }

    public static TimeSpan? TimeToLive(OutboxPushPayload push, string type, DateTime utcNow)
    {
        if (RingPushTypes.IsRing(type))
            return TimeSpan.FromSeconds(push.ExpiresAtUtc is { } ringEnds
                ? Math.Clamp(Math.Floor((ringEnds - utcNow).TotalSeconds), 1, RingMaxTtlSeconds)
                : RingMaxTtlSeconds);
        if (type == NotificationTypes.StayEnquiryRingMissed) return TimeSpan.FromSeconds(StayRingRules.MissedTtlSeconds);
        if (RingPushTypes.IsRingEnd(type)) return TimeSpan.FromSeconds(StayRingRules.RingEndTtlSeconds);
        if (push.ExpiresAtUtc is not { } expires) return null;
        return TimeSpan.FromSeconds(Math.Clamp(Math.Floor((expires - utcNow).TotalSeconds), 1, MaxTtl.TotalSeconds));
    }

    // Extras of a listing chat push (type ChatMessage); title and body come from the payload.
    public static Dictionary<string, string> ChatData(Guid conversationId, Guid? messageId, DateTime? createdAtUtc)
    {
        var data = new Dictionary<string, string> { ["conversation_id"] = conversationId.ToString() };
        if (messageId is { } id) data["message_id"] = id.ToString();
        if (createdAtUtc is { } at)
            data["created_at"] = new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
                .ToString(CultureInfo.InvariantCulture);
        return data;
    }

    // Extras of the report-to-owner push (type ListingReported).
    public static Dictionary<string, string> ReportData(Guid listingId, string listingType, string listingTitle) => new()
    {
        ["listing_id"] = listingId.ToString(),
        ["listing_type"] = listingType,
        ["listing_title"] = listingTitle,
    };

    public static int Size(IReadOnlyDictionary<string, string> data)
        => data.Sum(kv => Encoding.UTF8.GetByteCount(kv.Key) + Encoding.UTF8.GetByteCount(kv.Value));

    // Cuts the body, then the title. Routing keys are never touched.
    private static bool Shrink(Dictionary<string, string> data)
    {
        var shortened = false;
        foreach (var key in new[] { BodyKey, TitleKey })
        {
            var excess = Size(data) - MaxDataBytes;
            if (excess <= 0) break;
            if (!data.TryGetValue(key, out var text) || text.Length == 0) continue;
            data[key] = Cut(text, Encoding.UTF8.GetByteCount(text) - excess);
            shortened = true;
        }
        return shortened;
    }

    // At most maxBytes of UTF-8 including the ellipsis, never half a character.
    private static string Cut(string text, int maxBytes)
    {
        var room = maxBytes - Ellipsis.Length;
        if (room <= 0) return string.Empty;
        var kept = new StringBuilder();
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            used += rune.Utf8SequenceLength;
            if (used > room) break;
            kept.Append(rune.ToString());
        }
        return kept.Append(Ellipsis).ToString();
    }
}
