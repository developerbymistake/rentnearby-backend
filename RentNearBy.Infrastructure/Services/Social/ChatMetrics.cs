using System.Diagnostics.Metrics;

namespace RentNearBy.Infrastructure.Services.Social;

// Chat delivery metrics on the shared Meter RentNearBy.Outings. Static so the hub, flush queue and services call it without
// wiring. Tags carry outcomes only, never a user, room or message id.
public static class ChatMetrics
{
    public const string MeterName = "RentNearBy.Outings";

    private static readonly Meter Meter = new(MeterName);
    private static readonly Histogram<double> SendDuration = Meter.CreateHistogram<double>("chat.send.duration", "ms");
    private static readonly Counter<long> SendRefused = Meter.CreateCounter<long>("chat.send.refused");
    private static readonly Counter<long> SendReplayed = Meter.CreateCounter<long>("chat.send.replayed");
    private static readonly Counter<long> EventQueued = Meter.CreateCounter<long>("chat.event.queued");
    private static readonly Counter<long> EventSent = Meter.CreateCounter<long>("chat.event.sent");
    private static readonly Counter<long> EventFailed = Meter.CreateCounter<long>("chat.event.failed");
    private static readonly Histogram<double> FlushLagMs = Meter.CreateHistogram<double>("chat.flush.lag", "ms");
    private static readonly Counter<long> FlushDroppedCounter = Meter.CreateCounter<long>("chat.flush.dropped");
    private static readonly Counter<long> FlushDroppedAlias = Meter.CreateCounter<long>("hub.flush.dropped");
    private static readonly Counter<long> RevokePublishFailedCounter = Meter.CreateCounter<long>("hub.revoke.publish_failed");
    private static readonly Counter<long> WatchEndPublishFailedCounter = Meter.CreateCounter<long>("hub.watchend.publish_failed");
    private static readonly Counter<long> RevokeHealedCounter = Meter.CreateCounter<long>("hub.revoke.healed");
    private static readonly Counter<long> PushSweepCounter = Meter.CreateCounter<long>("chat.push.sweep");
    private static readonly Histogram<double> PushSweepLagSeconds = Meter.CreateHistogram<double>("chat.push.sweep.lag", "s");
    private static readonly Counter<long> ReadRateLimited = Meter.CreateCounter<long>("chat.read.rate_limited");
    private static readonly Counter<long> SyncRequests = Meter.CreateCounter<long>("chat.sync.requests");
    private static readonly Counter<long> GapReported = Meter.CreateCounter<long>("chat.gap.reported");
    private static readonly Counter<long> HubReconnect = Meter.CreateCounter<long>("hub.reconnect");
    private static readonly Counter<long> LockType = Meter.CreateCounter<long>("chat.send.lock_type");
    private static readonly Counter<long> ClientEvents = Meter.CreateCounter<long>("chat.client.events");
    private static readonly Histogram<double> ClientMs = Meter.CreateHistogram<double>("chat.client.duration", "ms");

    static ChatMetrics() { }

    // Forces the static initialiser so the instruments exist as soon as the stats service starts.
    public static void Register() { }

    public static void Sent(TimeSpan took, string kind) => SendDuration.Record(took.TotalMilliseconds, Tag("kind", kind));

    public static void Refused(string type) => SendRefused.Add(1, Tag("type", type));

    public static void Replayed() => SendReplayed.Add(1);

    public static void Queued(string name) => EventQueued.Add(1, Tag("event", name));

    public static void Delivered(string name) => EventSent.Add(1, Tag("event", name));

    public static void Failed(string name) => EventFailed.Add(1, Tag("event", name));

    public static void FlushLag(TimeSpan lag) => FlushLagMs.Record(Math.Max(0, lag.TotalMilliseconds));

    public static void FlushDropped()
    {
        FlushDroppedCounter.Add(1);
        FlushDroppedAlias.Add(1);
    }

    // A session end that could not be announced to the other instances (cause: not_connected or error).
    public static void RevokePublishFailed(string cause) => RevokePublishFailedCounter.Add(1, Tag("cause", cause));

    // An outing watch end that could not be announced to the other instances (cause: not_connected or error).
    public static void WatchEndPublishFailed(string cause) => WatchEndPublishFailedCounter.Add(1, Tag("cause", cause));

    // A session found revoked by the sweep (its revoke message never arrived): its sockets were ended.
    public static void RevokeHealed() => RevokeHealedCounter.Add(1);

    // Age of the oldest pending push marker found by a sweep tick (0 when there is none): the alert signal for a push backlog.
    public static void PushSweepLag(TimeSpan age) => PushSweepLagSeconds.Record(Math.Max(0, age.TotalSeconds));

    // The chat push sweep (outcome: swept, pushed, skipped, failed, giveup, window_expired, backoff_skipped).
    public static void PushSweep(string outcome, long count = 1) => PushSweepCounter.Add(count, Tag("outcome", outcome));

    public static void ReadLimited() => ReadRateLimited.Add(1);

    public static void Sync(string reason) => SyncRequests.Add(1, Tag("reason", reason));

    public static void Gap() => GapReported.Add(1);

    public static void Reconnect(bool seenBefore) => HubReconnect.Add(1, Tag("seen_before", seenBefore));

    public static void LockUsed(string lockKind) => LockType.Add(1, Tag("lock", lockKind));

    public static void Client(string name, string tag, long? value)
    {
        ClientEvents.Add(1, new KeyValuePair<string, object?>("name", name), new KeyValuePair<string, object?>("tag", tag));
        if (value is { } v && name is "reconnect_ms" or "gap_fill" or "ack_ms")
            ClientMs.Record(v, Tag("name", name));
    }

    private static KeyValuePair<string, object?> Tag(string key, object? value) => new(key, value);
}
