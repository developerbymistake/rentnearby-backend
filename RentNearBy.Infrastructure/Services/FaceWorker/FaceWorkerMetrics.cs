using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using RentNearBy.Core.Interfaces.Face;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

public sealed class FaceWorkerMetrics
{
    public const string MeterName = "RentNearBy.Face";
    public const string TotalStage = "total";

    private readonly Meter _meter = new(MeterName);
    private readonly Histogram<double> _stageMs;
    private readonly ConcurrentDictionary<string, LatencyWindow> _windows = new();
    private long _claimed, _passed, _rejected, _deadLettered, _retried, _deferred, _staleRequeued, _lost, _claimFailures, _processFailed;

    public FaceWorkerMetrics()
    {
        _stageMs = _meter.CreateHistogram<double>("face.stage.ms", "ms", "Time of one stage of one check");
        _meter.CreateObservableCounter("face.check.claimed", () => Claimed);
        _meter.CreateObservableCounter("face.check.passed", () => Passed);
        _meter.CreateObservableCounter("face.check.rejected", () => Rejected);
        _meter.CreateObservableCounter("face.check.dead_lettered", () => DeadLettered);
        _meter.CreateObservableCounter("face.check.retried", () => Retried);
        _meter.CreateObservableCounter("face.check.process_failed", () => ProcessFailed);
    }

    public long Claimed => Interlocked.Read(ref _claimed);
    public long Passed => Interlocked.Read(ref _passed);
    public long Rejected => Interlocked.Read(ref _rejected);
    public long DeadLettered => Interlocked.Read(ref _deadLettered);
    public long Retried => Interlocked.Read(ref _retried);
    public long Deferred => Interlocked.Read(ref _deferred);
    public long StaleRequeued => Interlocked.Read(ref _staleRequeued);
    public long Lost => Interlocked.Read(ref _lost);
    public long ProcessFailed => Interlocked.Read(ref _processFailed);
    public long ClaimFailures => Interlocked.Read(ref _claimFailures);

    public void OnClaimed() => Interlocked.Increment(ref _claimed);
    public void OnPassed() => Interlocked.Increment(ref _passed);
    public void OnRejected() => Interlocked.Increment(ref _rejected);
    public void OnDeadLettered() => Interlocked.Increment(ref _deadLettered);
    public void OnRetried() => Interlocked.Increment(ref _retried);
    public void OnDeferred() => Interlocked.Increment(ref _deferred);
    public void OnStaleRequeued(int count) => Interlocked.Add(ref _staleRequeued, count);
    public void OnLost() => Interlocked.Increment(ref _lost);
    public void OnProcessFailed() => Interlocked.Increment(ref _processFailed);
    public void OnClaimFailed() => Interlocked.Increment(ref _claimFailures);

    public void RecordStage(string stage, double milliseconds)
    {
        _stageMs.Record(milliseconds, new KeyValuePair<string, object?>("stage", stage));
        _windows.GetOrAdd(stage, _ => new LatencyWindow()).Add(milliseconds);
    }

    public (double P50, double P95, double P99) Percentiles(string stage)
        => _windows.TryGetValue(stage, out var w) ? w.Percentiles() : (0, 0, 0);

    public IReadOnlyCollection<string> Stages => _windows.Keys.ToArray();
}

public sealed class LatencyWindow(int capacity = 512)
{
    private readonly double[] _ring = new double[capacity];
    private readonly object _gate = new();
    private int _next;
    private int _count;

    public void Add(double value)
    {
        lock (_gate)
        {
            _ring[_next] = value;
            _next = (_next + 1) % _ring.Length;
            if (_count < _ring.Length) _count++;
        }
    }

    public (double P50, double P95, double P99) Percentiles()
    {
        double[] copy;
        lock (_gate) copy = _ring.Take(_count).ToArray();
        if (copy.Length == 0) return (0, 0, 0);
        Array.Sort(copy);
        return (NearestRank(copy, 0.50), NearestRank(copy, 0.95), NearestRank(copy, 0.99));
    }

    public static double NearestRank(double[] sorted, double p)
        => sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
}

public sealed class FaceStageClock(Action<string, double> record, TimeProvider? clock = null) : IFaceStageClock
{
    private readonly Action<string, double> _record = record;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public IDisposable Stage(string name) => new Scope(this, name, _clock.GetTimestamp());

    private sealed class Scope(FaceStageClock owner, string name, long start) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            owner._record(name, owner._clock.GetElapsedTime(start).TotalMilliseconds);
        }
    }
}
