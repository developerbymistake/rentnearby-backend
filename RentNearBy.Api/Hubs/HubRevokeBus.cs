using Microsoft.AspNetCore.SignalR;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Core.Models.Social;
using StackExchange.Redis;

namespace RentNearBy.Api.Hubs;

// Frozen interface (BE-FANOUT wires HubSessionRevoker to it): ends every ChatHub socket of a user on EVERY instance.
public interface IHubRevokeBus
{
    Task PublishAsync(Guid userId, string reason, CancellationToken ct = default);
}

// Ends the sockets this instance holds for one user: tells the app why, then aborts. The notices go out in parallel with a short
// timeout so one slow client never holds the others; every socket is aborted whatever happened to its notice.
public sealed class LocalSessionEnder(HubConnectionRegistry registry, IHubContext<ChatHub> hub, ILogger<LocalSessionEnder> logger)
{
    public static readonly TimeSpan NoticeTimeout = TimeSpan.FromSeconds(2);

    internal TimeSpan NoticeWait { get; set; } = NoticeTimeout;

    // Every socket of the user (explicit logout of all devices, role change, pause).
    public Task EndAsync(Guid userId, string reason) => EndAsync(registry.Of(userId), reason); // at most HubConnectionRegistry.MaxPerUser connections

    // Only these sockets (one dead session of a user who is signed in on another device too).
    public async Task EndAsync(IEnumerable<HubCallerContext> sockets, string reason)
    {
        var contexts = sockets.ToList();
        await Task.WhenAll(contexts.Select(c => NoticeAsync(c, reason)));
        foreach (var context in contexts) // batch-loop: the sockets of one user or one session
        {
            try
            {
                context.Abort();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "social.hub.revoke_abort_failed {ConnectionId}", context.ConnectionId);
            }
        }
    }

    private async Task NoticeAsync(HubCallerContext context, string reason)
    {
        try
        {
            await hub.Clients.Client(context.ConnectionId).SendAsync(SocialHubEventNames.SessionEnded, new { reason }).WaitAsync(NoticeWait);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "social.hub.revoke_failed {ConnectionId}", context.ConnectionId);
        }
    }
}

// Single instance (backplane off): the local sockets are the only sockets.
public sealed class LocalHubRevokeBus(LocalSessionEnder ender) : IHubRevokeBus
{
    public Task PublishAsync(Guid userId, string reason, CancellationToken ct = default) => ender.EndAsync(userId, reason);
}

// Several instances: this instance always ends its own sockets directly (never depends on its subscription); the Redis channel
// only carries the revoke to the OTHER instances, each message tagged with the sender so the sender ignores its own echo.
public sealed class RedisHubRevokeBus : IHubRevokeBus, IHostedService, IAsyncDisposable
{
    private readonly string _connection;
    private readonly RedisChannel _channel;
    private readonly LocalSessionEnder _ender;
    private readonly ILogger<RedisHubRevokeBus> _logger;
    private IConnectionMultiplexer? _redis;
    private CancellationTokenSource? _stop;
    private Task? _connecting;
    public string Origin { get; } = Guid.NewGuid().ToString("N");

    public RedisHubRevokeBus(string connection, string channelPrefix, LocalSessionEnder ender, ILogger<RedisHubRevokeBus> logger)
    {
        _connection = connection;
        _channel = RedisChannel.Literal(channelPrefix + ":revoke");
        _ender = ender;
        _logger = logger;
    }

    public static string Encode(Guid userId, string origin, string reason) => userId.ToString("N") + "|" + origin + "|" + reason;

    public static bool TryDecode(string? message, out Guid userId, out string origin, out string reason)
    {
        userId = Guid.Empty;
        origin = reason = string.Empty;
        if (message is null || message.Length < 66 || message[32] != '|' || message[65] != '|'
            || !Guid.TryParseExact(message[..32], "N", out userId)
            || !Guid.TryParseExact(message[33..65], "N", out _))
        {
            userId = Guid.Empty;
            return false;
        }
        origin = message[33..65];
        reason = message[66..];
        return true;
    }

    // A message from another instance ends this instance's sockets; our own echo was already handled at publish time.
    public async Task OnMessageAsync(string? message)
    {
        if (!TryDecode(message, out var userId, out var origin, out var reason) || origin == Origin) return;
        try
        {
            await _ender.EndAsync(userId, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "social.hub.revoke_message_failed {UserId}", userId);
        }
    }

    // Does not block host start: connects and subscribes in the background, retrying until Redis is reachable.
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        _connecting = ConnectLoopAsync(_stop.Token);
        return Task.CompletedTask;
    }

    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var options = ConfigurationOptions.Parse(_connection);
                options.AbortOnConnectFail = false; // SE.Redis reconnects and resubscribes by itself after an outage
                _redis ??= await ConnectionMultiplexer.ConnectAsync(options);
                await _redis.GetSubscriber().SubscribeAsync(_channel, (channel, value) => { _ = OnMessageAsync(value); }); // OnMessageAsync never throws
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "social.hub.revoke_bus_connect_retry");
                try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; }
                if (delay < TimeSpan.FromSeconds(30)) delay *= 2;
            }
        }
    }

    // Test seam: the real transport is the Redis subscriber; returns false when there is no connection.
    internal Func<string, Task<bool>>? Transport { get; set; }

    private async Task<bool> SendAsync(string message)
    {
        if (Transport is { } custom) return await custom(message);
        if (_redis is not { IsConnected: true } redis) return false;
        await redis.GetSubscriber().PublishAsync(_channel, message);
        return true;
    }

    // The local sockets end first and a failure there never stops the announcement to the other instances. A message that cannot be
    // sent is logged and counted once: no in-request retry, the sweep (HubSessionSweeper) ends those sockets within its interval.
    public async Task PublishAsync(Guid userId, string reason, CancellationToken ct = default)
    {
        try
        {
            await _ender.EndAsync(userId, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "social.hub.revoke_local_failed {UserId}", userId);
        }
        var cause = "not_connected";
        try
        {
            if (await SendAsync(Encode(userId, Origin, reason))) return;
        }
        catch (Exception ex)
        {
            cause = "error";
            _logger.LogWarning(ex, "social.hub.revoke_publish_failed {UserId}", userId);
        }
        ChatMetrics.RevokePublishFailed(cause);
        _logger.LogWarning("social.hub.revoke_not_announced {UserId} {Cause}", userId, cause);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop?.Cancel();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _stop?.Cancel();
        if (_redis is not null) await _redis.CloseAsync();
    }
}

// Backstop for a revoke message that never reached this instance (Redis outage, lost message, a revoke written straight to the
// database): the bus is the primary path, this only heals what it missed. Every sweep takes the DISTINCT session ids of this
// instance's sockets, asks ISessionCache.InactiveAsync once (one multi-key read plus one `= ANY(@ids)` statement per 500 ids, never
// one query per session) and ends ONLY the sockets of a dead session: the user's other devices stay. An unhealthy cache layer, or any
// failed lookup, ends nothing and counts for nothing. Two strikes: a session is ended only when it was found dead by two CONSECUTIVE
// successful sweeps (a failover, replica lag or a wrong answer cannot mass-close sockets on one bad read). Sessions are ended with
// bounded parallelism inside a time budget; what is left stays dead and goes first on the next tick. Runs sequentially every
// Every + jitter, so a tick never overlaps the previous one.
public sealed class HubSessionSweeper(HubConnectionRegistry registry, IServiceScopeFactory scopes, LocalSessionEnder ender, ILogger<HubSessionSweeper> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan Jitter = TimeSpan.FromSeconds(15);
    public const string EndedReason = "loggedOut";
    public const int CloseParallelism = 32;
    public static readonly TimeSpan CloseBudget = TimeSpan.FromSeconds(30);

    internal TimeSpan Budget { get; set; } = CloseBudget;

    private HashSet<Guid> _previousDead = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested) // batch-loop: one sweep per Every + jitter
            {
                await Task.Delay(Every + TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * Jitter.TotalMilliseconds), stoppingToken);
                try
                {
                    await SweepOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "social.hub.sweep_failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Returns the users who had a socket ended.
    internal async Task<IReadOnlyCollection<Guid>> SweepOnceAsync(CancellationToken ct)
    {
        var bySession = new Dictionary<Guid, (Guid UserId, List<HubCallerContext> Sockets)>();
        foreach (var (userId, context) in registry.Snapshot()) // batch-loop: this instance's sockets, bounded by the connection count
        {
            var principal = context.User;
            // An admin token's session lives in the admin session store, not in Sessions: checking it here would end every admin socket.
            if (principal?.FindFirst("actor_type")?.Value == "admin") continue;
            if (!Guid.TryParse(principal?.FindFirst("session_id")?.Value, out var sessionId)) continue;
            if (!bySession.TryGetValue(sessionId, out var entry)) bySession[sessionId] = entry = (userId, []);
            entry.Sockets.Add(context);
        }
        if (bySession.Count == 0) return [];
        IReadOnlySet<Guid>? dead;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            dead = await scope.ServiceProvider.GetRequiredService<ISessionCache>().InactiveAsync(bySession.Keys.ToList(), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "social.hub.sweep_check_failed");
            return [];
        }
        if (dead is null)
        {
            logger.LogWarning("social.hub.sweep_skipped session cache unhealthy");
            return [];
        }
        var confirmed = dead.Where(id => bySession.ContainsKey(id) && _previousDead.Contains(id)).ToList();
        _previousDead = dead.Where(bySession.ContainsKey).ToHashSet();
        if (confirmed.Count == 0) return [];
        var ended = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);
        try
        {
            await Parallel.ForEachAsync(confirmed, new ParallelOptions { MaxDegreeOfParallelism = CloseParallelism, CancellationToken = budget.Token },
                async (sessionId, token) => // batch-loop: only the sessions confirmed dead twice, 32 at a time
                {
                    var entry = bySession[sessionId];
                    var end = ender.EndAsync(entry.Sockets, EndedReason);
                    try
                    {
                        await end.WaitAsync(token);
                        ChatMetrics.RevokeHealed();
                        ended.Add(entry.UserId);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        _ = end.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "social.hub.sweep_end_failed");
                    }
                });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("social.hub.sweep_budget_exhausted {Budget}; the rest goes first on the next tick", Budget);
        }
        return ended.Distinct().ToList();
    }
}
