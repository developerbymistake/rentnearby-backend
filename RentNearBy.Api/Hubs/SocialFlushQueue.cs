using System.Diagnostics;
using System.Threading.Channels;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Api.Hubs;

public sealed record SocialFlush(IReadOnlyCollection<SocialHubEvent> Events, long EnqueuedAt = 0);

// Shard count (0 = Social:FlushShards, else 4), per-shard capacity and the timings; the defaults are the production values.
public sealed record SocialFlushOptions
{
    public int Shards { get; init; }
    public int ShardCapacity { get; init; } = SocialFlushQueue.Capacity;
    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan OverflowMinInterval { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan OverflowPoll { get; init; } = TimeSpan.FromMilliseconds(250);
    public int OverflowJitterMs { get; init; } = 2000;
    // Window for the "everybody" fallback (more than MaxAffectedUsers hurt); a smaller audience uses 1 ms per user, between the two.
    public int OverflowAllJitterMs { get; init; } = 20_000;
    public int RestartJitterMs { get; init; } = 8000;
    public int MaxAffectedUsers { get; init; } = 20_000;
}

// ISocialRealtime: the request only enqueues (never awaits the hub). N shards (hash of the receiving user), each a bounded
// drop-oldest channel with ONE reader: one user stays strictly in enqueue order while the shards run in parallel.
// A drop is counted (hub.flush.dropped) and remembers the users it hurt; the monitor then sends them ONE jittered DmResync
// (overflow), at most once per OverflowMinInterval, so a burst never turns into a sync herd. On stop the queue drains for up to
// DrainTimeout and then tells the clients of THIS instance to resync with a random delay. Scale-out needs the Redis backplane.
public sealed class SocialFlushQueue : BackgroundService, ISocialRealtime
{
    public const int Capacity = 10_000;
    public const int DefaultShards = 4;

    private readonly SocialHubEvents _sender;
    private readonly ILogger<SocialFlushQueue> _logger;
    private readonly SocialFlushOptions _options;
    private readonly Channel<SocialFlush>[] _shards;
    private readonly CancellationTokenSource _drain = new();
    private readonly object _gate = new();
    private readonly HashSet<Guid> _affected = [];
    private bool _affectedAll;
    private bool _pending;
    private bool _sentOnce;
    private long _lastResync;
    private Task[]? _shardTasks;
    private bool _stopped;

    public SocialFlushQueue(SocialHubEvents sender, ILogger<SocialFlushQueue> logger, IConfiguration? config = null, SocialFlushOptions? options = null)
    {
        _sender = sender;
        _logger = logger;
        _options = options ?? new SocialFlushOptions();
        var count = _options.Shards > 0 ? _options.Shards : int.TryParse(config?["Social:FlushShards"], out var c) && c > 0 ? c : DefaultShards;
        _shards = new Channel<SocialFlush>[Math.Clamp(count, 1, 32)];
        for (var i = 0; i < _shards.Length; i++)
            _shards[i] = Channel.CreateBounded<SocialFlush>(
                new BoundedChannelOptions(_options.ShardCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
                OnDropped);
    }

    public int ShardCount => _shards.Length;

    public Task SendAsync(IReadOnlyCollection<SocialHubEvent> events)
    {
        if (events.Count == 0) return Task.CompletedTask;
        var now = Stopwatch.GetTimestamp();
        foreach (var e in events) ChatMetrics.Queued(e.Event);
        if (_shards.Length == 1)
        {
            _shards[0].Writer.TryWrite(new SocialFlush(events.ToList(), now));
            return Task.CompletedTask;
        }

        var buckets = new List<SocialHubEvent>?[_shards.Length];
        foreach (var e in events) (buckets[ShardOf(e)] ??= []).Add(e);
        for (var i = 0; i < buckets.Length; i++)
            if (buckets[i] is { } list) _shards[i].Writer.TryWrite(new SocialFlush(list, now));
        return Task.CompletedTask;
    }

    // The receiving user decides the shard (RoomKey is ignored): a user's message, unread and every other event share one
    // shard, so the order the client sees is the enqueue order whichever producer set a RoomKey.
    public static int ShardFor(Guid userId, int shards) => (int)((uint)userId.GetHashCode() % (uint)shards);

    private int ShardOf(SocialHubEvent e) => ShardFor(e.UserId, _shards.Length);

    private void OnDropped(SocialFlush flush)
    {
        ChatMetrics.FlushDropped();
        MarkAffected(flush.Events.Select(e => e.UserId));
    }

    private void MarkAffected(IEnumerable<Guid> users)
    {
        lock (_gate)
        {
            _pending = true;
            if (_affectedAll) return;
            foreach (var u in users)
            {
                if (_affected.Count >= _options.MaxAffectedUsers)
                {
                    _affectedAll = true;
                    _affected.Clear();
                    return;
                }
                _affected.Add(u);
            }
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var token = _drain.Token;
        _shardTasks = _shards.Select(ch => Task.Run(() => RunShardAsync(ch, token))).ToArray();
        return Task.WhenAll(_shardTasks.Append(MonitorOverflowAsync(stoppingToken)));
    }

    private async Task RunShardAsync(Channel<SocialFlush> channel, CancellationToken drainToken)
    {
        try
        {
            await foreach (var flush in channel.Reader.ReadAllAsync(drainToken))
            {
                ChatMetrics.FlushLag(Stopwatch.GetElapsedTime(flush.EnqueuedAt));
                try
                {
                    await _sender.SendNowAsync(flush.Events, drainToken, failed => MarkAffected(flush.Events.Select(e => e.UserId).Where(u => failed.Contains(SocialHubEventNames.Group(u))).Distinct()));
                }
                catch (Exception ex) when (!drainToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "social.hub.flush_failed");
                    MarkAffected(flush.Events.Select(e => e.UserId));
                }
            }
        }
        catch (OperationCanceledException) when (drainToken.IsCancellationRequested)
        {
            _logger.LogWarning("social.hub.flush_drain_cancelled");
        }
    }

    private async Task MonitorOverflowAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.OverflowPoll);
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) await SendOverflowResyncAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("social.hub.flush_stopped");
        }
    }

    private async Task SendOverflowResyncAsync()
    {
        List<Guid>? users;
        lock (_gate)
        {
            if (!_pending) return;
            if (_sentOnce && Stopwatch.GetElapsedTime(_lastResync) < _options.OverflowMinInterval) return;
            _pending = false;
            _sentOnce = true;
            _lastResync = Stopwatch.GetTimestamp();
            users = _affectedAll ? null : new List<Guid>(_affected);
            _affected.Clear();
            _affectedAll = false;
        }

        _logger.LogWarning("social.hub.overflow_resync {Users}", users?.Count ?? -1);
        var groups = users?.Select(SocialHubEventNames.Group).ToList();
        var jitter = users is null ? _options.OverflowAllJitterMs : Math.Clamp(users.Count, _options.OverflowJitterMs, Math.Max(_options.OverflowJitterMs, _options.OverflowAllJitterMs));
        if (await _sender.SendResyncAsync(groups, DmResyncReasons.Overflow, jitter)) return;
        lock (_gate)
        {
            _pending = true;
            if (users is null) _affectedAll = true;
            else if (!_affectedAll) _affected.UnionWith(users);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_shardTasks is { } tasks && !_stopped)
        {
            _stopped = true;
            foreach (var ch in _shards) ch.Writer.TryComplete();
            try
            {
                await Task.WhenAll(tasks).WaitAsync(_options.DrainTimeout, cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                _logger.LogWarning("social.hub.flush_drain_timeout");
                _drain.Cancel();
                try
                {
                    await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(1));
                }
                catch (Exception inner)
                {
                    _logger.LogWarning(inner, "social.hub.flush_drain_abort");
                }
            }

            await _sender.SendLocalResyncAsync(DmResyncReasons.Restart, _options.RestartJitterMs);
        }

        await base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _drain.Dispose();
        base.Dispose();
    }
}
