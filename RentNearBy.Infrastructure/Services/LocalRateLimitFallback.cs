using System.Collections.Concurrent;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;

namespace RentNearBy.Infrastructure.Services;

// Per-instance token bucket. It answers ONLY while Redis cannot (breaker open, Redis error, no Redis for the read
// counter), so a Redis outage never turns every limit off. Permits taken here are never given back.
public sealed class LocalRateLimitFallback(TimeProvider? clock = null) : IReadLimiter
{
    public const int MaxKeys = 200_000;
    private const int SweepEvery = 4096;

    private sealed class Bucket(double tokens, long atMs, long windowMs)
    {
        public double Tokens = tokens;
        public long AtMs = atMs;
        public long WindowMs = windowMs;
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new();
    private int _calls;

    public int Count => _buckets.Count;

    public RateLimitResult Take(string key, int max, TimeSpan window, int permits = 1)
    {
        permits = Math.Max(1, permits);
        var windowMs = Math.Max(1, (long)window.TotalMilliseconds);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (Interlocked.Increment(ref _calls) % SweepEvery == 0) Sweep(now);

        var bucket = _buckets.GetOrAdd(key, _ => new Bucket(max, now, windowMs));
        lock (bucket)
        {
            var elapsed = Math.Max(0, now - bucket.AtMs);
            bucket.Tokens = Math.Min(max, bucket.Tokens + (double)elapsed * max / windowMs);
            bucket.AtMs = now;
            bucket.WindowMs = windowMs;
            if (bucket.Tokens >= permits)
            {
                bucket.Tokens -= permits;
                return new RateLimitResult(true, (int)bucket.Tokens, null);
            }
            var waitMs = (long)Math.Ceiling((permits - bucket.Tokens) * windowMs / Math.Max(1, max));
            return new RateLimitResult(false, 0, RateLimitRetry.WholeSeconds(Math.Max(1, waitMs)));
        }
    }

    public Task<RateLimitResult> HitAsync(string windowKey, int max, TimeSpan window)
        => Task.FromResult(Take(windowKey, max, window));

    private void Sweep(long now)
    {
        foreach (var pair in _buckets) // batch-loop: bounded by MaxKeys, runs once per 4096 calls
        {
            if (now - Volatile.Read(ref pair.Value.AtMs) > pair.Value.WindowMs)
                _buckets.TryRemove(pair);
        }
        if (_buckets.Count > MaxKeys) _buckets.Clear();
    }
}
