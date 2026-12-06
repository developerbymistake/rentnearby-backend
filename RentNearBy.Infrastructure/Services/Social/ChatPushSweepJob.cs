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
// retried every tick; only the loud window_expired (30 min) ends a marker, because a chat push that late is worthless.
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

    private readonly IChatPushSweepStore _store;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private int _pushed;
    private int _failureLogs;

    public ChatPushSweepJob(IJobDb jobs, IOutboxSignal signal, TimeProvider clock, ILogger<ChatPushSweepJob> logger)
        : this(new ChatPushSweepStore(jobs, signal), clock, logger)
    {
    }

    internal ChatPushSweepJob(IChatPushSweepStore store, TimeProvider clock, ILogger logger)
    {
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
        for (var chunk = 0; chunk < MaxChunksPerTick; chunk++) // batch-loop: at most MaxChunksPerTick chunks of ChunkSize per tick
        {
            var batch = await _store.PendingAsync(cursor, now - Grace, ChunkSize, ct);
            if (first) ChatMetrics.PushSweepLag(batch.Count == 0 ? TimeSpan.Zero : now - batch[0].MarkerAt);
            first = false;
            if (batch.Count == 0) break;
            var nothingToPush = new bool[batch.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, batch.Count), new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct },
                async (i, token) => nothingToPush[i] = await SweepOneAsync(batch[i], now, token));
            var done = batch.Where((_, i) => nothingToPush[i]).Select(p => (p.RoomId, p.Seq)).ToList();
            if (done.Count > 0) await _store.SettleAsync(done, ct);
            cursor = PendingCursor.From(batch[^1]);
            if (batch.Count < ChunkSize) break;
        }
        return _pushed;
    }

    // true = nothing to push: the marker is deleted by the chunk's settle. false = the pushes were claimed (marker already taken in
    // the same statement), someone else took it, or the attempt failed and the marker stays for the next tick.
    private async Task<bool> SweepOneAsync(PendingPush marker, DateTime now, CancellationToken ct)
    {
        try
        {
            ChatMetrics.PushSweep("swept");
            if (marker.SenderId is not { } sender || marker.MessageAt is not { } sentAt) return Skipped();
            var remaining = sentAt + SocialPushCopy.ChatPushLife - now;
            if (remaining <= TimeSpan.Zero) return Skipped();
            var rows = await _store.FanAsync(marker, ct);
            if (rows.Count == 0 || rows[0].Blocked) return Skipped();
            var plan = SocialChatService.PlanFanOut(rows, sender, marker.RoomId,
                new ChatMessageDto { Seq = marker.Seq, CreatedAt = sentAt }, marker.SenderName, withEvents: false);
            if (plan.Pushes.Count == 0) return Skipped();
            var claimed = await _store.ClaimAndPushAsync(marker, plan.Pushes.Select(p => p with { Expires = remaining }).ToList(), ct);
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
            if (Interlocked.Increment(ref _failureLogs) <= MaxFailureLogsPerTick)
                _logger.LogWarning(ex, "chat.push.sweep message failed {RoomId} {Seq}", marker.RoomId, marker.Seq);
            return false;
        }
    }

    private bool Skipped()
    {
        ChatMetrics.PushSweep("skipped");
        return true;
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
