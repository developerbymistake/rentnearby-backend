using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace RentNearBy.Infrastructure.Services;

// Log event ids of the edge walls (ARCH section 6, observability). Ids only in log text.
public static class EdgeLogEvents
{
    public static readonly EventId BreakerOpen = new(7203, "outings.cache.breaker_open");
    public static readonly EventId LockTimeout = new(7204, "outings.lock.timeout");
    public static readonly EventId HubConnectionsHigh = new(7207, "hub.connections.high");
    public static readonly EventId LimitFallback = new(7208, "outings.limits.local_fallback");
}

// Singleton. Tags carry outcomes only, never a user, session or outing id.
public sealed class EdgeMetrics : IDisposable
{
    public const string MeterName = "RentNearBy.Outings";

    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Counter<long> _breakerOpen;
    private readonly Counter<long> _redisOom;
    private readonly Counter<long> _lockTimeout;
    private readonly Counter<long> _localFallback;
    private readonly Counter<long> _sessionCache;
    private readonly Counter<long> _hubEvicted;
    private Func<int>? _hubConnections;
    private long _breakerOpenTotal;
    private long _lockTimeoutTotal;
    private long _localFallbackTotal;
    private long _sessionHits;
    private long _sessionMisses;

    public EdgeMetrics(IMeterFactory? meterFactory = null)
    {
        _ownsMeter = meterFactory is null;
        _meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        _breakerOpen = _meter.CreateCounter<long>("redis.breaker.open");
        _redisOom = _meter.CreateCounter<long>("redis.oom");
        _lockTimeout = _meter.CreateCounter<long>("db.lock.timeout");
        _localFallback = _meter.CreateCounter<long>("limits.local_fallback");
        _sessionCache = _meter.CreateCounter<long>("session.cache");
        _hubEvicted = _meter.CreateCounter<long>("hub.evicted");
        _meter.CreateObservableGauge("hub.connections", () => _hubConnections?.Invoke() ?? 0);
        Social.ChatMetrics.Register();
    }

    public Meter Meter => _meter;

    public long BreakerOpenTotal => Interlocked.Read(ref _breakerOpenTotal);
    public long LockTimeoutTotal => Interlocked.Read(ref _lockTimeoutTotal);
    public long LocalFallbackTotal => Interlocked.Read(ref _localFallbackTotal);
    public long SessionHits => Interlocked.Read(ref _sessionHits);
    public long SessionMisses => Interlocked.Read(ref _sessionMisses);

    public void BreakerOpened()
    {
        Interlocked.Increment(ref _breakerOpenTotal);
        _breakerOpen.Add(1);
    }

    public void RedisOom() => _redisOom.Add(1);

    public void LockTimedOut()
    {
        Interlocked.Increment(ref _lockTimeoutTotal);
        _lockTimeout.Add(1);
    }

    public void LocalFallbackUsed()
    {
        Interlocked.Increment(ref _localFallbackTotal);
        _localFallback.Add(1);
    }

    public void SessionCache(bool hit)
    {
        Interlocked.Increment(ref hit ? ref _sessionHits : ref _sessionMisses);
        _sessionCache.Add(1, new KeyValuePair<string, object?>("result", hit ? "hit" : "miss"));
    }

    public void HubEvicted() => _hubEvicted.Add(1);

    public void ObserveHubConnections(Func<int> read) => _hubConnections = read;

    public int HubConnections => _hubConnections?.Invoke() ?? 0;

    public void Dispose()
    {
        if (_ownsMeter) _meter.Dispose();
    }
}
