using System.Diagnostics.Metrics;
using System.Threading.Channels;
using RentNearBy.Core.Interfaces.Social;

namespace RentNearBy.Api.Hubs;

public sealed record SocialFlush(IReadOnlyCollection<SocialHubEvent> Events);

// ISocialRealtime: the request only enqueues (never awaits the hub). Bounded at 10,000 flushes, drop-oldest; every drop is
// counted (hub.flush.dropped). One reader drains in order. Single API instance: a scale-out needs the Redis backplane.
public sealed class SocialFlushQueue(SocialHubEvents sender, ILogger<SocialFlushQueue> logger) : BackgroundService, ISocialRealtime
{
    public const int Capacity = 10_000;

    private static readonly Meter Meter = new("RentNearBy.Outings");
    private static readonly Counter<long> Dropped = Meter.CreateCounter<long>("hub.flush.dropped");

    private readonly Channel<SocialFlush> _channel = Channel.CreateBounded<SocialFlush>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
        _ => Dropped.Add(1));

    public Task SendAsync(IReadOnlyCollection<SocialHubEvent> events)
    {
        if (events.Count > 0) _channel.Writer.TryWrite(new SocialFlush(events.ToList()));
        return Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var flush in _channel.Reader.ReadAllAsync(stoppingToken))
                await sender.SendNowAsync(flush.Events);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("social.hub.flush_stopped");
        }
    }
}
