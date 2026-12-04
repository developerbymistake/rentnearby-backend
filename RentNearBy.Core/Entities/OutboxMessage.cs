namespace RentNearBy.Core.Entities;

// Transactional outbox: inserted in the same transaction as its cause, published by the relay with publisher confirms.
// Key is unique, so a producer that runs twice writes the message once.
public class OutboxMessage
{
    public long Id { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Exchange { get; set; } = string.Empty;
    public string RoutingKey { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public short Attempts { get; set; }
    public DateTime? PublishedAt { get; set; }
    public string? LastError { get; set; }
}

public static class OutboxTargets
{
    public const string PushExchange = "rnb.push";
    public const string PushRoutingKey = "send";

    // Fan-out (broadcast, new job): one push row per page of recipients, page n due n * spacing seconds after the cause.
    public const int FanOutPageSize = 500;
    public const int FanOutPageSpacingSeconds = 2;
}

// Payload of a push outbox row (also the FCM data map). NotificationId is set when an inbox row exists.
// Kind, ExpiresAtUtc and Data are optional trailing members so older rows still parse; Kind null = a normal visible push.
// Kind names the notification type when there is no inbox row; a payload past ExpiresAtUtc is never sent; ExceptToken is never sent to.
public sealed record OutboxPushPayload(
    string Key, Guid UserId, Guid? NotificationId, string Title, string Body, string? Route, string? ArgsJson, string Tag, int Attempt = 0,
    string? Kind = null, DateTime? ExpiresAtUtc = null, IReadOnlyDictionary<string, string>? Data = null, string? ExceptToken = null,
    // D-14 / FB-23: the device tokens copied in the same transaction that deletes them (suspend, role change); delivery uses
    // these instead of the token lookup. Only the last pushes before a sign-out carry them.
    IReadOnlyList<string>? TargetTokens = null,
    // A fan-out page: the recipients (UserId is then Guid.Empty, NotificationId null and Kind names the type).
    IReadOnlyList<Guid>? UserIds = null);
