using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RentNearBy.Infrastructure.Services.Outings;

// Meter RentNearBy.Outings (pattern TaxiRequestMetrics). No exporter is deployed: the once-per-minute outings.stats line
// snapshots the counters, and alerts read the log event ids 7201-7208. Singleton.
public sealed class OutingMetrics : IDisposable
{
    public const string MeterName = "RentNearBy.Outings";

    public static readonly EventId SeatDrift = new(7201, "plans.seats.drift");
    public static readonly EventId FeedSlow = new(7202, "plans.feed.slow");
    public static readonly EventId BreakerOpen = new(7203, "plans.cache.breaker_open");
    public static readonly EventId LockTimeout = new(7204, "plans.lock.timeout");
    public static readonly EventId ReconcileLag = new(7205, "plans.reconcile.lag");
    public static readonly EventId PoolPressure = new(7206, "plans.pool.pressure");
    public static readonly EventId HubConnectionsHigh = new(7207, "hub.connections.high");
    public static readonly EventId RateLimitFallback = new(7208, "outings.ratelimit.local");

    public static readonly TimeSpan FeedSlowWarning = TimeSpan.FromMilliseconds(150);

    private readonly Meter _meter = new(MeterName);
    private readonly Histogram<double> _feedMs;
    private readonly Counter<long> _cacheHit;
    private readonly Counter<long> _cacheMiss;
    private readonly Counter<long> _pageQueries;
    private readonly Counter<long> _hidden;
    private readonly Counter<long> _seatDrift;

    private long _feeds;
    private long _feedTicks;
    private long _hits;
    private long _misses;
    private long _queries;
    private long _dropped;
    private long _slow;
    private long _lastDrift = -1;
    private long _lastAuditAtTicks;

    public OutingMetrics()
    {
        _feedMs = _meter.CreateHistogram<double>("plans.feed.duration", "ms");
        _cacheHit = _meter.CreateCounter<long>("plans.cache.hit");
        _cacheMiss = _meter.CreateCounter<long>("plans.cache.miss");
        _pageQueries = _meter.CreateCounter<long>("plans.feed.page_queries");
        _hidden = _meter.CreateCounter<long>("plans.admin.hidden");
        _seatDrift = _meter.CreateCounter<long>("plans.seats.drift");
    }

    // dropped = ids of the page the overlay left out (mine, blocked, no longer live).
    public void FeedServed(TimeSpan took, int served, int pageIds)
    {
        _feedMs.Record(took.TotalMilliseconds);
        Interlocked.Increment(ref _feeds);
        Interlocked.Add(ref _feedTicks, took.Ticks);
        Interlocked.Add(ref _dropped, Math.Max(0, pageIds - served));
        if (took > FeedSlowWarning) Interlocked.Increment(ref _slow);
    }

    public void CacheHit()
    {
        _cacheHit.Add(1, new KeyValuePair<string, object?>("cache", "page"));
        Interlocked.Increment(ref _hits);
    }

    public void CacheMiss()
    {
        _cacheMiss.Add(1, new KeyValuePair<string, object?>("cache", "page"));
        Interlocked.Increment(ref _misses);
    }

    public void PageQuery()
    {
        _pageQueries.Add(1);
        Interlocked.Increment(ref _queries);
    }

    public void Hidden(bool hidden) => _hidden.Add(1, new KeyValuePair<string, object?>("hidden", hidden));

    public void SeatAudit(int drifted, DateTime atUtc)
    {
        if (drifted > 0) _seatDrift.Add(drifted);
        Interlocked.Exchange(ref _lastDrift, drifted);
        Interlocked.Exchange(ref _lastAuditAtTicks, atUtc.Ticks);
    }

    public OutingStats Snapshot()
    {
        var feeds = Interlocked.Read(ref _feeds);
        var ticks = Interlocked.Read(ref _feedTicks);
        var auditTicks = Interlocked.Read(ref _lastAuditAtTicks);
        var drift = Interlocked.Read(ref _lastDrift);
        return new OutingStats(
            feeds,
            feeds == 0 ? 0 : TimeSpan.FromTicks(ticks / feeds).TotalMilliseconds,
            Interlocked.Read(ref _slow),
            Interlocked.Read(ref _hits),
            Interlocked.Read(ref _misses),
            Interlocked.Read(ref _queries),
            Interlocked.Read(ref _dropped),
            drift < 0 ? null : (int)drift,
            auditTicks == 0 ? null : new DateTime(auditTicks, DateTimeKind.Utc));
    }

    public void Dispose() => _meter.Dispose();
}

public sealed record OutingStats(
    long Feeds, double FeedMeanMs, long FeedSlow, long CacheHits, long CacheMisses, long PageQueries, long OverlayDropped,
    int? LastSeatDrift, DateTime? LastSeatAuditAt);

// One outings.stats line per minute; a feed mean above the warning in that minute logs 7202.
public sealed class OutingStatsLogService(OutingMetrics metrics, ILogger<OutingStatsLogService> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Every);
        var last = metrics.Snapshot();
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var now = metrics.Snapshot();
            var feeds = now.Feeds - last.Feeds;
            logger.LogInformation("outings.stats {Feeds} {SlowFeeds} {CacheHits} {CacheMisses} {PageQueries} {OverlayDropped}",
                feeds, now.FeedSlow - last.FeedSlow, now.CacheHits - last.CacheHits, now.CacheMisses - last.CacheMisses,
                now.PageQueries - last.PageQueries, now.OverlayDropped - last.OverlayDropped);
            if (feeds > 0 && (now.FeedSlow - last.FeedSlow) * 20 > feeds)
                logger.LogWarning(OutingMetrics.FeedSlow, "plans.feed.slow {SlowFeeds} of {Feeds}", now.FeedSlow - last.FeedSlow, feeds);
            last = now;
        }
    }
}
