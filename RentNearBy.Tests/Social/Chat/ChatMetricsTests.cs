using System.Diagnostics.Metrics;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social.Chat;

[Collection(RentNearBy.Tests.Support.ChatProcessStateCollection.Name)]
public class ChatMetricsTests
{
    private static List<(string Name, long Value, Dictionary<string, object?> Tags)> Capture(Action act)
    {
        var seen = new List<(string, long, Dictionary<string, object?>)>();
        using var l = new MeterListener();
        l.InstrumentPublished = (i, ml) => { if (i.Meter.Name == ChatMetrics.MeterName) ml.EnableMeasurementEvents(i); };
        l.SetMeasurementEventCallback<long>((i, v, t, _) => { lock (seen) seen.Add((i.Name, v, t.ToArray().ToDictionary(x => x.Key, x => x.Value))); });
        l.SetMeasurementEventCallback<double>((i, v, t, _) => { lock (seen) seen.Add((i.Name, (long)v, t.ToArray().ToDictionary(x => x.Key, x => x.Value))); });
        l.Start();
        act();
        l.RecordObservableInstruments();
        return seen;
    }

    [Fact]
    public void Counters_increment_with_expected_tags()
    {
        var m = Capture(() =>
        {
            ChatMetrics.Sent(TimeSpan.FromMilliseconds(12), "dm");
            ChatMetrics.Refused("QuotaExceeded");
            ChatMetrics.Replayed();
            ChatMetrics.Queued("DmMessage");
            ChatMetrics.Delivered("DmMessage");
            ChatMetrics.Failed("DmMessage");
            ChatMetrics.FlushLag(TimeSpan.FromMilliseconds(5));
            ChatMetrics.ReadLimited();
            ChatMetrics.Sync("resume");
            ChatMetrics.Gap();
            ChatMetrics.Reconnect(true);
            ChatMetrics.LockUsed("room");
        });
        Assert.Contains(m, x => x.Name == "chat.send.duration" && x.Value == 12 && (string)x.Tags["kind"]! == "dm");
        Assert.Contains(m, x => x.Name == "chat.send.refused" && (string)x.Tags["type"]! == "QuotaExceeded");
        Assert.Contains(m, x => x.Name == "chat.send.replayed");
        Assert.Contains(m, x => x.Name == "chat.event.queued" && (string)x.Tags["event"]! == "DmMessage");
        Assert.Contains(m, x => x.Name == "chat.event.sent");
        Assert.Contains(m, x => x.Name == "chat.event.failed");
        Assert.Contains(m, x => x.Name == "chat.flush.lag" && x.Value == 5);
        Assert.Contains(m, x => x.Name == "chat.read.rate_limited");
        Assert.Contains(m, x => x.Name == "chat.sync.requests" && (string)x.Tags["reason"]! == "resume");
        Assert.Contains(m, x => x.Name == "chat.gap.reported");
        Assert.Contains(m, x => x.Name == "hub.reconnect" && (bool)x.Tags["seen_before"]!);
        Assert.Contains(m, x => x.Name == "chat.send.lock_type" && (string)x.Tags["lock"]! == "room");
    }

    [Fact]
    public void Flush_dropped_counts_both_the_new_name_and_the_old_alias()
    {
        var m = Capture(ChatMetrics.FlushDropped);
        Assert.Contains(m, x => x.Name == "chat.flush.dropped");
        Assert.Contains(m, x => x.Name == "hub.flush.dropped");
    }

    [Fact]
    public void Client_event_counts_and_records_duration_only_for_timing_names()
    {
        var m = Capture(() => { ChatMetrics.Client("ack_ms", "ws", 40); ChatMetrics.Client("parse_fail", "other", 7); });
        Assert.True(m.Count(x => x.Name == "chat.client.events") >= 2);
        Assert.Contains(m, x => x.Name == "chat.client.duration" && x.Value == 40);
        Assert.DoesNotContain(m, x => x.Name == "chat.client.duration" && x.Value == 7);
    }

    [Fact]
    public void Telemetry_rejects_unknown_name_empty_and_oversized_batches()
    {
        static ChatTelemetryBatchDto Batch(int n, string name = "ack_ms")
            => new() { Events = Enumerable.Range(0, n).Select(_ => new ChatTelemetryEventDto { Name = name, Value = 1 }).ToList() };
        Assert.Null(SocialChatTelemetryHandlers.Validate(Batch(100)));
        Assert.NotNull(SocialChatTelemetryHandlers.Validate(Batch(101)));
        Assert.NotNull(SocialChatTelemetryHandlers.Validate(Batch(0)));
        Assert.NotNull(SocialChatTelemetryHandlers.Validate(null));
        Assert.NotNull(SocialChatTelemetryHandlers.Validate(Batch(1, "message_text")));
    }

    [Fact]
    public void Telemetry_event_has_no_text_or_body_field_and_tags_are_bounded()
    {
        var names = typeof(ChatTelemetryEventDto).GetProperties().Select(p => p.Name.ToLowerInvariant()).ToList();
        Assert.DoesNotContain("text", names);
        Assert.DoesNotContain("body", names);
        Assert.DoesNotContain("message", names);
        Assert.Equal("other", SocialChatTelemetryHandlers.SafeTag(new Dictionary<string, string> { ["path"] = "hello world free text" }));
        Assert.Equal("other", SocialChatTelemetryHandlers.SafeTag(null));
        Assert.Equal("hub_down", SocialChatTelemetryHandlers.SafeTag(new Dictionary<string, string> { ["path"] = "hub_down" }));
        Assert.Equal("throttled", SocialChatTelemetryHandlers.SafeTag(new Dictionary<string, string> { ["why"] = "throttled", ["type"] = "FormatException" }));
    }

    [Fact]
    public void App_wire_shape_binds_value_and_tags()
    {
        var json = """{"events":[{"name":"send_path","value":1,"at":"2026-12-06T10:00:00Z","tags":{"path":"rest"},"roomId":"x"}]}""";
        var b = System.Text.Json.JsonSerializer.Deserialize<ChatTelemetryBatchDto>(json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Null(SocialChatTelemetryHandlers.Validate(b));
        Assert.Equal(1, b.Events[0].Value);
        Assert.Equal("rest", SocialChatTelemetryHandlers.SafeTag(b.Events[0].Tags));
    }

    [Fact]
    public void Limit_is_six_batches_a_minute_per_user()
    {
        var l = SocialChatTelemetryHandlers.Limit(Guid.NewGuid());
        Assert.Equal(6, l.Max);
        Assert.Equal(TimeSpan.FromMinutes(1), l.Window);
    }
}
