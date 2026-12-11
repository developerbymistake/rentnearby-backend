using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceWorker;

namespace RentNearBy.Tests.FaceWorker;

// An in-memory table that applies the same guards as FaceWorkerSql (the SQL text itself is pinned in FaceWorkerSqlTests).
internal sealed class FakeWorkStore : IFaceWorkStore
{
    public sealed class Row
    {
        public Guid Id = Guid.NewGuid();
        public Guid UserId = Guid.NewGuid();
        public string Key = $"{Guid.NewGuid():D}:1";
        public string State = FaceCheckStates.Queued;
        public int Attempt;
        public string? Reason;
        public string[] Frames = ["a", "b", "c", "d"];
        public DateTime StartedAt;
        public DateTime CreatedAt = DateTime.UtcNow;
        public DateTime? NotBefore;
    }

    private readonly object _gate = new();
    public readonly List<Row> Rows = [];
    public int Claims;
    public bool ClaimThrows;
    public bool FinishThrows;
    public int FinishThrowsTimes;
    public bool RequeueThrows;
    public int PassThrowsTimes;
    public int RequeueDelay = -1;
    public bool FinishMoves = true;
    public bool PassMoves = true;
    public readonly List<string> Calls = [];

    public Row Add(string state = FaceCheckStates.Queued, int attempt = 0)
    {
        var row = new Row { State = state, Attempt = attempt };
        lock (_gate) Rows.Add(row);
        return row;
    }

    public Task<FaceWorkItem?> ClaimAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            Claims++;
            if (ClaimThrows) throw new InvalidOperationException("db down");
            var row = Rows.Where(r => r.State == FaceCheckStates.Queued && (r.NotBefore is null || r.NotBefore <= DateTime.UtcNow)).OrderBy(r => r.Id).FirstOrDefault();
            if (row is null) return Task.FromResult<FaceWorkItem?>(null);
            row.State = FaceCheckStates.Running;
            row.Attempt++;
            row.StartedAt = DateTime.UtcNow;
            return Task.FromResult<FaceWorkItem?>(new FaceWorkItem(row.Id, row.UserId, row.Key, "blink,turn_left", 2, 4, row.Frames, null, null, null, null, null, row.Attempt, DateTime.UtcNow));
        }
    }

    public Task<bool> CompletePassAsync(Guid checkId, int attempt, FacePassData pass, int reviewSeconds, CancellationToken ct)
    {
        lock (_gate)
        {
            if (PassThrowsTimes-- > 0) throw new InvalidOperationException("db down");
            Calls.Add($"pass:{reviewSeconds}");
            var row = Rows.Single(r => r.Id == checkId);
            if (!PassMoves || row.State != FaceCheckStates.Running || row.Attempt != attempt) return Task.FromResult(false);
            row.State = FaceCheckStates.AwaitingAdmin;
            return Task.FromResult(true);
        }
    }

    public Task<bool> FinishRejectedAsync(Guid checkId, int attempt, Guid userId, string state, string reasonCode, string? modelVersion, CancellationToken ct)
    {
        lock (_gate)
        {
            if (FinishThrows || FinishThrowsTimes-- > 0) throw new InvalidOperationException("db down");
            Calls.Add($"finish:{state}:{reasonCode}");
            var row = Rows.Single(r => r.Id == checkId);
            if (!FinishMoves || row.State != FaceCheckStates.Running || row.Attempt != attempt) return Task.FromResult(false);
            row.State = state;
            row.Reason = reasonCode;
            return Task.FromResult(true);
        }
    }

    public Task<bool> RequeueAsync(Guid checkId, int attempt, int maxAttempts, bool refund, int retryDelaySeconds, CancellationToken ct)
    {
        lock (_gate)
        {
            if (RequeueThrows) throw new InvalidOperationException("db down");
            Calls.Add($"requeue:{(refund ? "refund" : "keep")}");
            RequeueDelay = retryDelaySeconds;
            var row = Rows.Single(r => r.Id == checkId);
            if (row.State != FaceCheckStates.Running || row.Attempt != attempt || row.Attempt - (refund ? 1 : 0) >= maxAttempts) return Task.FromResult(false);
            row.State = FaceCheckStates.Queued;
            row.NotBefore = refund ? null : DateTime.UtcNow.AddSeconds(retryDelaySeconds * row.Attempt);
            if (refund) row.Attempt--;
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<Guid>> RequeueStaleAsync(TimeSpan timeout, int maxAttempts, int batch, CancellationToken ct)
    {
        lock (_gate)
        {
            var stale = Rows.Where(r => r.State == FaceCheckStates.Running && r.StartedAt < DateTime.UtcNow - timeout && r.Attempt < maxAttempts).ToList();
            stale.ForEach(r => r.State = FaceCheckStates.Queued);
            return Task.FromResult<IReadOnlyList<Guid>>(stale.Select(r => r.Id).ToList());
        }
    }

    public Task<IReadOnlyList<FaceRowRef>> ExpireQueuedAsync(TimeSpan maxAge, int batch, CancellationToken ct)
    {
        lock (_gate)
        {
            var due = Rows.Where(r => r.State == FaceCheckStates.Queued && r.Attempt == 0 && r.CreatedAt < DateTime.UtcNow - maxAge).Take(batch).ToList();
            due.ForEach(r => { r.State = FaceCheckStates.Error; r.Reason = FaceReasonCodes.Error; });
            return Task.FromResult<IReadOnlyList<FaceRowRef>>(due.Select(r => new FaceRowRef(r.Id, r.UserId, r.Key)).ToList());
        }
    }

    public Task<IReadOnlyList<FaceRowRef>> StaleDeadAsync(TimeSpan timeout, int maxAttempts, int batch, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<FaceRowRef>>(Rows
                .Where(r => r.State == FaceCheckStates.Running && r.StartedAt < DateTime.UtcNow - timeout && r.Attempt >= maxAttempts)
                .Select(r => new FaceRowRef(r.Id, r.UserId, r.Key, r.Attempt)).ToList());
    }

    public Task<FaceQueueStats> StatsAsync(int cap, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(new FaceQueueStats(Rows.Count(r => r.State == FaceCheckStates.Queued), Rows.Count(r => r.State == FaceCheckStates.Running), 0));
    }
}

internal sealed class FakeSettler : IFaceCheckSettler
{
    public readonly List<(Guid CheckId, string State)> Settled = [];
    public readonly List<string?> Reasons = [];

    public Task SettleAsync(Guid userId, Guid checkId, string idempotencyKey, string checkState, string? reasonCode = null)
    {
        lock (Settled) { Settled.Add((checkId, checkState)); Reasons.Add(reasonCode); }
        return Task.CompletedTask;
    }
}

internal sealed class FakeFlags(bool on = true) : IFaceFlags
{
    public bool On = on;
    public Task<bool> VerifyEnabledAsync() => Task.FromResult(On);
    public Task<bool> GateEnabledAsync() => Task.FromResult(true);
    public void Invalidate() { }
}

internal sealed class FakeRunner(Func<FaceWorkItem, CancellationToken, Task<FaceStageOutcome>> run) : IFaceStageRunner
{
    public readonly List<FaceWorkItem> Seen = [];

    public Task<FaceStageOutcome> RunAsync(FaceWorkItem item, IFaceStageClock clock, CancellationToken ct)
    {
        lock (Seen) Seen.Add(item);
        return run(item, ct);
    }

    public static FaceStageOutcome Pass(params string[] keep)
        => new FaceStageOutcome.Passed(new FacePassData(0.8f, 0.9f, true, "ok", false, null, new byte[512], keep.Length == 0 ? ["a"] : keep, "m1"));

    public static FaceStageOutcome Reject(string reason = FaceReasonCodes.NoMatch, string state = FaceCheckStates.AutoRejected)
        => new FaceStageOutcome.Rejected(state, reason, "m1");
}

// Only the calls the worker makes are real; the rest throws so a stray call fails a test.
internal sealed class FakeSessions : IFaceSessionStore
{
    public bool PayloadThrows;
    public string? Payload = "{\"t\":1}";
    public bool IsAvailable => true;
    public Task<string?> GetPayloadAsync(Guid checkId) => PayloadThrows ? throw new FaceStoreUnavailableException() : Task.FromResult(Payload);
    public Task<bool> TryStartAsync(FaceSessionRecord s, TimeSpan a, TimeSpan b) => throw new NotSupportedException();
    public Task<FaceSessionRecord?> GetSessionAsync(Guid id) => throw new NotSupportedException();
    public Task<bool> NonceAliveAsync(Guid id) => throw new NotSupportedException();
    public Task<bool> ConsumeNonceAsync(Guid id) => throw new NotSupportedException();
    public Task<bool> TryClaimAsync(Guid id, TimeSpan ttl) => throw new NotSupportedException();
    public Task<bool> ClaimHeldAsync(Guid id) => throw new NotSupportedException();
    public Task ReleaseClaimAsync(Guid id) => throw new NotSupportedException();
    public Task<bool> TrySetReplayAsync(string h, TimeSpan ttl) => throw new NotSupportedException();
    public Task ReleaseActiveAsync(Guid userId, Guid sessionId) => throw new NotSupportedException();
    public Task SetPayloadAsync(Guid checkId, string json, TimeSpan ttl) => throw new NotSupportedException();
    public Task DeletePayloadAsync(Guid checkId) => throw new NotSupportedException();
    public Task SetResultAsync(Guid checkId, FaceResult result, TimeSpan ttl) => throw new NotSupportedException();
    public Task<FaceResult?> GetResultAsync(Guid checkId) => throw new NotSupportedException();
}

internal static class WorkerTestKit
{
    public static IOptions<FaceWorkerOptions> Options(Action<FaceWorkerOptions>? tweak = null)
    {
        var o = new FaceWorkerOptions { CheckTimeoutSeconds = 1, StaleRunningSeconds = 5, PausedPollSeconds = 1, IdlePollMilliseconds = 50, ShutdownGraceSeconds = 2 };
        tweak?.Invoke(o);
        return Microsoft.Extensions.Options.Options.Create(o);
    }

    public static FaceCheckProcessor Processor(FakeWorkStore store, FakeSessions sessions, FakeSettler settler, FakeRunner runner, FaceWorkerMetrics metrics, Action<FaceWorkerOptions>? tweak = null)
        => new(store, runner, sessions, settler, Options(tweak), metrics, NullLogger<FaceCheckProcessor>.Instance);
}
