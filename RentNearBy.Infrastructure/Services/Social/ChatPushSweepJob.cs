using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using static RentNearBy.Infrastructure.Services.Social.SocialSql;

namespace RentNearBy.Infrastructure.Services.Social;

internal sealed class PendingPush
{
    public Guid RoomId { get; set; }
    public long Seq { get; set; }
    public DateTime MarkerAt { get; set; }
    public Guid? SenderId { get; set; }
    public string SenderName { get; set; } = string.Empty;
    public DateTime? MessageAt { get; set; }
}

internal readonly record struct PendingCursor(DateTime At, Guid RoomId, long Seq)
{
    public static PendingCursor From(PendingPush p) => new(p.MarkerAt, p.RoomId, p.Seq);
}

internal interface IChatPushSweepStore
{
    Task<IAsyncDisposable?> TryLockAsync(CancellationToken ct);
    Task<int> ExpireAsync(DateTime olderThanUtc, CancellationToken ct);
    Task<IReadOnlyList<PendingPush>> PendingAsync(PendingCursor after, DateTime toUtc, int limit, CancellationToken ct);
    Task<IReadOnlyList<SocialChatService.FanRow>> FanAsync(PendingPush message, CancellationToken ct);
    Task<bool> ClaimAndPushAsync(PendingPush message, IReadOnlyList<PushSpec> pushes, CancellationToken ct);
    Task SettleAsync(IReadOnlyCollection<(Guid RoomId, long Seq)> messages, CancellationToken ct);
}

// The durable repair for a chat push that was not confirmed (the insert failed twice inline, or the process died between the commit and
// the push). Every stored message wrote a ChatPushPending marker in its own transaction. Whoever writes the push (inline path or this
// job) takes the marker in the SAME statement (IChatPushClaim), so a message is pushed at most once whatever the read floor, a second
// instance or a lost delete; the advisory lock is only a performance aid. This job reads ONLY the markers that are still there (older
// than a short grace, oldest first, bounded chunks, 4 at a time), so its work is the failure rate, never the message rate. For each it
// re-runs the real fan-out (SocialChatService.RoomFanSql) at the CURRENT state, so read floor, mute, left and blocked are applied now
// and a message read in the meantime pushes nothing, then the same push builder, with the push life taken from the message age.
// "Nothing to push" markers (read, muted, message gone, too old) are deleted in one statement per chunk. A failing marker stays and is
// retried; only the loud window_expired (30 min) ends a marker, because a chat push that late is worthless. So persistent failures cannot
// starve newer markers, a per-instance in-memory hint (ChatPushBackoff, bounded, lost on restart: the marker and the window stay in the
// database) puts a marker that failed behind the others for an exponentially growing number of ticks: a backed-off marker is read and
// tried only with the budget the fresh markers left over, so with spare capacity it is still retried every tick.
public sealed class ChatPushSweepJob : BackgroundService
{
    public const string LockName = "chat-push-sweep";
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan Jitter = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);
    public const int ChunkSize = 200;
    public const int MaxChunksPerTick = 5;
    public const int Parallelism = 4;
    public const int MaxFailureLogsPerTick = 5;
    public const int MaxReadChunksPerTick = 20;

    private readonly IChatPushSweepStore _store;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly ChatPushBackoff _backoff;
    private int _pushed;
    private int _failureLogs;

    internal int BackoffHints => _backoff.Count;

    public ChatPushSweepJob(IJobDb jobs, IOutboxSignal signal, TimeProvider clock, ILogger<ChatPushSweepJob> logger)
        : this(new ChatPushSweepStore(jobs, signal), clock, logger)
    {
    }

    internal ChatPushSweepJob(IChatPushSweepStore store, TimeProvider clock, ILogger logger, int maxHints = ChatPushBackoff.MaxHints)
    {
        _backoff = new ChatPushBackoff(maxHints);
        _store = store;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested) // batch-loop: one tick per Every + jitter
            {
                await Task.Delay(Every + TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * Jitter.TotalMilliseconds), _clock, stoppingToken);
                await TickAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // Never throws (a failed tick is logged, counted and retried by the next one); returns the number of push rows written.
    internal async Task<int> TickAsync(CancellationToken ct)
    {
        try
        {
            await using var gate = await _store.TryLockAsync(ct);
            if (gate is null) return 0;
            return await SweepAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "chat.push.sweep tick failed");
            ChatMetrics.PushSweep("failed");
            return 0;
        }
    }

    private async Task<int> SweepAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var expired = await _store.ExpireAsync(now - Window, ct);
        if (expired > 0)
        {
            _logger.LogError("chat.push.sweep window expired: {Count} pending pushes older than {Window} were dropped unsent", expired, Window);
            ChatMetrics.PushSweep("window_expired", expired);
        }
        var cursor = new PendingCursor(DateTime.MinValue, Guid.Empty, 0);
        var first = true;
        _pushed = 0;
        _failureLogs = 0;
        var tick = _backoff.NextTick();
        var budget = ChunkSize * MaxChunksPerTick;
        var deferred = new List<PendingPush>();
        var skipped = 0;
        for (var read = 0; read < MaxReadChunksPerTick && budget > 0; read++) // batch-loop: bounded reads; only fresh markers use the work budget
        {
            var batch = await _store.PendingAsync(cursor, now - Grace, ChunkSize, ct);
            if (first) ChatMetrics.PushSweepLag(batch.Count == 0 ? TimeSpan.Zero : now - batch[0].MarkerAt);
            first = false;
            if (batch.Count == 0) break;
            var fresh = new List<PendingPush>(batch.Count);
            foreach (var marker in batch) // batch-loop: one chunk
            {
                if (!_backoff.IsBackedOff(marker, tick)) fresh.Add(marker);
                else if (deferred.Count < ChunkSize * MaxChunksPerTick) deferred.Add(marker);
                else skipped++;
            }
            if (fresh.Count > budget)
            {
                fresh.RemoveRange(budget, fresh.Count - budget);
                cursor = PendingCursor.From(fresh[^1]);
                budget = 0;
            }
            else
            {
                cursor = PendingCursor.From(batch[^1]);
                budget -= fresh.Count;
            }
            await ProcessAsync(fresh, now, ct);
            if (batch.Count < ChunkSize) break;
        }
        if (budget > 0 && deferred.Count > 0)
        {
            var retry = deferred.OrderBy(_backoff.DueTick).Take(budget).ToList();
            skipped += deferred.Count - retry.Count;
            await ProcessAsync(retry, now, ct);
        }
        else skipped += deferred.Count;
        if (skipped > 0) ChatMetrics.PushSweep("backoff_skipped", skipped);
        return _pushed;
    }

    private async Task ProcessAsync(List<PendingPush> batch, DateTime now, CancellationToken ct)
    {
        if (batch.Count == 0) return;
        var nothingToPush = new bool[batch.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, batch.Count), new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct },
            async (i, token) => nothingToPush[i] = await SweepOneAsync(batch[i], now, token));
        var done = batch.Where((_, i) => nothingToPush[i]).Select(p => (p.RoomId, p.Seq)).ToList();
        if (done.Count > 0) await _store.SettleAsync(done, ct);
    }

    // true = nothing to push: the marker is deleted by the chunk's settle. false = the pushes were claimed (marker already taken in
    // the same statement), someone else took it, or the attempt failed and the marker stays for the next tick.
    private async Task<bool> SweepOneAsync(PendingPush marker, DateTime now, CancellationToken ct)
    {
        try
        {
            ChatMetrics.PushSweep("swept");
            if (marker.SenderId is not { } sender || marker.MessageAt is not { } sentAt) return Skipped(marker);
            var remaining = sentAt + SocialPushCopy.ChatPushLife - now;
            if (remaining <= TimeSpan.Zero) return Skipped(marker);
            var rows = await _store.FanAsync(marker, ct);
            if (rows.Count == 0 || rows[0].Blocked) return Skipped(marker);
            var plan = SocialChatService.PlanFanOut(rows, sender, marker.RoomId,
                new ChatMessageDto { Seq = marker.Seq, CreatedAt = sentAt }, marker.SenderName, withEvents: false);
            if (plan.Pushes.Count == 0) return Skipped(marker);
            var claimed = await _store.ClaimAndPushAsync(marker, plan.Pushes.Select(p => p with { Expires = remaining }).ToList(), ct);
            _backoff.Forget(marker);
            if (!claimed) return false;
            Interlocked.Add(ref _pushed, plan.Pushes.Count);
            ChatMetrics.PushSweep("pushed", plan.Pushes.Count);
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ChatMetrics.PushSweep("failed");
            _backoff.Failed(marker);
            if (Interlocked.Increment(ref _failureLogs) <= MaxFailureLogsPerTick)
                _logger.LogWarning(ex, "chat.push.sweep message failed {RoomId} {Seq}", marker.RoomId, marker.Seq);
            return false;
        }
    }

    private bool Skipped(PendingPush marker)
    {
        _backoff.Forget(marker);
        ChatMetrics.PushSweep("skipped");
        return true;
    }
}

// Per-instance failure hint (not state of record): which markers failed in recent ticks and from which tick they are due again. Bounded
// (MaxHints); when full and nothing is stale a new failure is simply not recorded, so that marker stays an ordinary fresh one.
internal sealed class ChatPushBackoff
{
    public const int MaxHints = 5000;
    public const int MaxSkipExponent = 4;
    private const int StaleAfterTicks = 8;

    private readonly Dictionary<(Guid, long), (int Strikes, long Due)> _hints = new();
    private readonly int _max;
    private long _tick;

    public ChatPushBackoff(int max = MaxHints) => _max = max;

    public int Count
    {
        get { lock (_hints) return _hints.Count; }
    }

    public long NextTick()
    {
        lock (_hints)
        {
            _tick++;
            Prune();
            return _tick;
        }
    }

    public bool IsBackedOff(PendingPush marker, long tick)
    {
        lock (_hints) return _hints.TryGetValue((marker.RoomId, marker.Seq), out var h) && h.Due > tick;
    }

    public long DueTick(PendingPush marker)
    {
        lock (_hints) return _hints.TryGetValue((marker.RoomId, marker.Seq), out var h) ? h.Due : 0;
    }

    public void Failed(PendingPush marker)
    {
        var key = (marker.RoomId, marker.Seq);
        lock (_hints)
        {
            var strikes = _hints.TryGetValue(key, out var h) ? h.Strikes + 1 : 1;
            if (!_hints.ContainsKey(key) && _hints.Count >= _max) Prune();
            if (!_hints.ContainsKey(key) && _hints.Count >= _max) return;
            _hints[key] = (strikes, _tick + (1L << Math.Min(strikes, MaxSkipExponent)));
        }
    }

    public void Forget(PendingPush marker)
    {
        lock (_hints) _hints.Remove((marker.RoomId, marker.Seq));
    }

    // A hint long past its due tick was not retried: the marker is gone (pushed by another instance, window) or the sweep was starved.
    private void Prune()
    {
        List<(Guid, long)>? stale = null;
        foreach (var (key, h) in _hints)
            if (h.Due + StaleAfterTicks < _tick) (stale ??= []).Add(key);
        if (stale is not null) foreach (var key in stale) _hints.Remove(key);
    }
}

internal sealed class ChatPushSweepStore(IJobDb jobs, IOutboxSignal signal) : IChatPushSweepStore
{
    // Markers past the grace, oldest first from the tick's keyset cursor; the message and its sender are joined for the push copy. A marker
    // whose message is already purged comes back with a null sender and is settled without a push.
    internal const string PendingSql = """
        SELECT p."RoomId", p."Seq", p."CreatedAt" AS "MarkerAt", m."SenderId", COALESCE(u."Name", '') AS "SenderName", m."CreatedAt" AS "MessageAt"
        FROM "ChatPushPending" p
        LEFT JOIN "ChatMessages" m ON m."RoomId" = p."RoomId" AND m."Seq" = p."Seq" AND m."SystemKind" IS NULL
        LEFT JOIN "Users" u ON u."Id" = m."SenderId"
        WHERE p."CreatedAt" <= @to AND (p."CreatedAt", p."RoomId", p."Seq") > (@after, @room, @seq)
        ORDER BY p."CreatedAt", p."RoomId", p."Seq"
        LIMIT @limit
        """;

    internal const string ExpireSql = """DELETE FROM "ChatPushPending" WHERE "CreatedAt" < @before""";

    public async Task<IAsyncDisposable?> TryLockAsync(CancellationToken ct) => await PgAdvisoryLock.TryAcquireAsync(jobs, ChatPushSweepJob.LockName, ct);

    public async Task<int> ExpireAsync(DateTime olderThanUtc, CancellationToken ct)
    {
        await using var db = jobs.Create();
        return await db.Database.ExecuteSqlRawAsync(ExpireSql, [At("before", olderThanUtc)], ct);
    }

    public async Task<IReadOnlyList<PendingPush>> PendingAsync(PendingCursor after, DateTime toUtc, int limit, CancellationToken ct)
    {
        await using var db = jobs.Create();
        var rows = await db.Database.SqlQueryRaw<PendingPush>(PendingSql,
            At("after", after.At), At("to", toUtc), Uuid("room", after.RoomId), Long("seq", after.Seq), Int("limit", limit)).ToListAsync(ct);
        foreach (var r in rows)
        {
            r.MarkerAt = DateTime.SpecifyKind(r.MarkerAt, DateTimeKind.Utc);
            if (r.MessageAt is { } at) r.MessageAt = DateTime.SpecifyKind(at, DateTimeKind.Utc);
        }
        return rows;
    }

    public async Task<IReadOnlyList<SocialChatService.FanRow>> FanAsync(PendingPush message, CancellationToken ct)
    {
        await using var db = jobs.Create();
        return await db.Database.SqlQueryRaw<SocialChatService.FanRow>(SocialChatService.RoomFanSql,
            Uuid("me", message.SenderId ?? Guid.Empty), Uuid("room", message.RoomId), Long("seq", message.Seq)).ToListAsync(ct);
    }

    public async Task<bool> ClaimAndPushAsync(PendingPush message, IReadOnlyList<PushSpec> pushes, CancellationToken ct)
    {
        await using var db = jobs.Create();
        var claimed = await new DbChatPushClaim(db).ClaimAndPushAsync(message.RoomId, message.Seq, pushes, ct);
        if (claimed) signal.Wake();
        return claimed;
    }

    public async Task SettleAsync(IReadOnlyCollection<(Guid RoomId, long Seq)> messages, CancellationToken ct)
    {
        await using var db = jobs.Create();
        await new DbChatPushMarkers(db).ClearAsync(messages);
    }
}
