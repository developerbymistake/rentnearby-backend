using RentNearBy.Api.Extensions;
using RentNearBy.Api.Hubs;
using RentNearBy.Infrastructure.Services;

namespace RentNearBy.Api.Services;

// One line a minute with the edge counters (visible without a metrics exporter) and the socket high-water warning.
public sealed class EdgeStatsService(
    HubConnectionRegistry registry, EdgeMetrics metrics, RedisGuarded redis, ILogger<EdgeStatsService> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    public const int HighConnections = EdgeExtensions.MaxUpgradedConnections * 7 / 10;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        metrics.ObserveHubConnections(() => registry.Count);
        using var timer = new PeriodicTimer(Every);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var sockets = registry.Count;
                logger.LogInformation(
                    "edge.stats {Sockets} {RedisBreakerOpen} {BreakerOpens} {LockTimeouts} {LocalLimitAnswers} {SessionHits} {SessionMisses}",
                    sockets, redis.IsOpen, metrics.BreakerOpenTotal, metrics.LockTimeoutTotal, metrics.LocalFallbackTotal,
                    metrics.SessionHits, metrics.SessionMisses);
                if (sockets > HighConnections)
                    logger.LogWarning(EdgeLogEvents.HubConnectionsHigh, "hub.connections.high {Sockets} {Limit}", sockets, EdgeExtensions.MaxUpgradedConnections);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
