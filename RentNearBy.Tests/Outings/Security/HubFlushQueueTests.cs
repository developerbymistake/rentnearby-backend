using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Api.Hubs;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Outings.Security;

// R-M18: the request only enqueues. The queue holds 10,000 flushes; one more drops the OLDEST and is counted.
[Collection(RentNearBy.Tests.Support.ChatProcessStateCollection.Name)]
public class HubFlushQueueTests
{
    private static SocialFlushQueue Queue(HubSendLog sink)
        => new(new SocialHubEvents(sink, NullLogger<SocialHubEvents>.Instance), NullLogger<SocialFlushQueue>.Instance, null, new SocialFlushOptions { Shards = 1 });

    private static SocialHubEvent[] Flush(int number) => [new SocialHubEvent(Guid.NewGuid(), "e", number)];

    private static async Task<List<int>> DrainAsync(SocialFlushQueue queue, HubSendLog sink, int expected)
    {
        await queue.StartAsync(TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (sink.Log.Count < expected && DateTime.UtcNow < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        await queue.StopAsync(TestContext.Current.CancellationToken);
        return sink.Log.Sent.Where(s => s.Event == "e").Select(s => (int)s.Args[0]!).ToList();
    }

    [Fact]
    public async Task Ten_thousand_and_one_flushes_queued_drop_the_oldest_and_hub_flush_dropped_is_1()
    {
        long dropped = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "RentNearBy.Outings" && instrument.Name == "hub.flush.dropped") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref dropped, value));
        listener.Start();

        var sink = new HubSendLog();
        using var queue = Queue(sink);
        Assert.Equal(10_000, SocialFlushQueue.Capacity);

        for (var i = 0; i < SocialFlushQueue.Capacity; i++) await queue.SendAsync(Flush(i));
        Assert.Equal(0, Interlocked.Read(ref dropped));

        await queue.SendAsync(Flush(SocialFlushQueue.Capacity));
        Assert.Equal(1, Interlocked.Read(ref dropped));

        var numbers = await DrainAsync(queue, sink, SocialFlushQueue.Capacity);

        // Flush 0 (the oldest) is the one that went; 1..10,000 arrive in order.
        Assert.Equal(Enumerable.Range(1, SocialFlushQueue.Capacity), numbers);
        Assert.Equal(1, Interlocked.Read(ref dropped));
    }

    [Fact]
    public void The_queue_runs_four_shards_by_default_and_the_options_can_change_it()
    {
        var sink = new HubSendLog();
        var sender = new SocialHubEvents(sink, NullLogger<SocialHubEvents>.Instance);
        using var def = new SocialFlushQueue(sender, NullLogger<SocialFlushQueue>.Instance);
        using var two = new SocialFlushQueue(sender, NullLogger<SocialFlushQueue>.Instance, null, new SocialFlushOptions { Shards = 2 });
        Assert.Equal(SocialFlushQueue.DefaultShards, def.ShardCount);
        Assert.Equal(2, two.ShardCount);
    }

    [Fact]
    public async Task A_drop_sets_the_resync_flag_and_the_hurt_user_gets_one_overflow_resync()
    {
        var sink = new HubSendLog();
        using var queue = new SocialFlushQueue(new SocialHubEvents(sink, NullLogger<SocialHubEvents>.Instance), NullLogger<SocialFlushQueue>.Instance, null,
            new SocialFlushOptions { Shards = 1, ShardCapacity = 1, OverflowPoll = TimeSpan.FromMilliseconds(10) });
        var hurt = Guid.NewGuid();
        await queue.SendAsync([new SocialHubEvent(hurt, "e", 0)]);
        await queue.SendAsync([new SocialHubEvent(Guid.NewGuid(), "e", 1)]);

        await queue.StartAsync(TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (sink.Log.Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(10, TestContext.Current.CancellationToken);
        await queue.StopAsync(TestContext.Current.CancellationToken);

        Assert.Contains(sink.Log.Sent, s => s.Event == "DmResync" && s.Target.Contains(SocialHubEventNames.Group(hurt)));
    }

    [Fact]
    public async Task An_empty_flush_takes_no_slot()
    {
        var sink = new HubSendLog();
        using var queue = Queue(sink);

        await queue.SendAsync([]);
        await queue.SendAsync(Flush(7));

        Assert.Equal([7], await DrainAsync(queue, sink, 1));
    }

    [Fact]
    public async Task The_queue_keeps_its_own_copy_of_the_events()
    {
        var sink = new HubSendLog();
        using var queue = Queue(sink);
        var events = new List<SocialHubEvent> { new(Guid.NewGuid(), "e", 1) };

        await queue.SendAsync(events);
        events.Clear();

        Assert.Equal([1], await DrainAsync(queue, sink, 1));
    }
}
