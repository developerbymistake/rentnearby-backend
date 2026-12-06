using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services.Social;

// Tells the OTHER api instances that these users' chat unread totals changed, so their in-process ChatUnreadCache entries drop too.
public interface IUnreadInvalidationSignal
{
    void Publish(IReadOnlyCollection<Guid> users);
}

public static class UnreadSignalMessage
{
    // 500 ids x 33 bytes keeps one message near 16 KB however many members a send touches.
    public const int MaxUsersPerMessage = 500;

    public static string Encode(string origin, IReadOnlyCollection<Guid> users) => origin + "|" + string.Join(',', users.Select(u => u.ToString("N")));

    public static IEnumerable<string> EncodeChunks(string origin, IReadOnlyCollection<Guid> users)
        => users.Chunk(MaxUsersPerMessage).Select(chunk => Encode(origin, chunk));

    public static bool TryDecode(string? message, out string origin, out List<Guid> users)
    {
        origin = string.Empty;
        users = [];
        var cut = message?.IndexOf('|') ?? -1;
        if (cut < 1) return false;
        origin = message![..cut];
        foreach (var part in message[(cut + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (Guid.TryParseExact(part, "N", out var id)) users.Add(id);
        return true;
    }
}

// Redis pub/sub signal, used only when the chat backplane connection is configured. Own echo is ignored (already invalidated
// locally); a lost message is bounded by the cache TTL (5 s).
public sealed class RedisUnreadInvalidationSignal : IUnreadInvalidationSignal, IHostedService, IAsyncDisposable
{
    private readonly string _connection;
    private readonly RedisChannel _channel;
    private readonly ILogger<RedisUnreadInvalidationSignal> _logger;
    private readonly string _origin = Guid.NewGuid().ToString("N");
    private volatile IConnectionMultiplexer? _redis;
    private CancellationTokenSource? _stop;

    public RedisUnreadInvalidationSignal(string connection, string channelPrefix, ILogger<RedisUnreadInvalidationSignal> logger)
    {
        _connection = connection;
        _channel = RedisChannel.Literal(channelPrefix + ":unread");
        _logger = logger;
    }

    // Test seam: the real send goes to Redis; a test gives its own sender and decides when "connected".
    internal Action<string>? SendOverride { get; set; }

    public string Origin => _origin;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        ChatUnreadCache.Signal = this;
        _ = ConnectLoopAsync(_stop.Token);
        return Task.CompletedTask;
    }

    internal void OnMessage(string? message)
    {
        if (UnreadSignalMessage.TryDecode(message, out var origin, out var users) && origin != _origin)
            ChatUnreadCache.InvalidateLocal(users);
    }

    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested) // batch-loop: reconnect backoff, ends at the first subscription
        {
            try
            {
                var options = ConfigurationOptions.Parse(_connection);
                options.AbortOnConnectFail = false;
                _redis ??= await ConnectionMultiplexer.ConnectAsync(options);
                await _redis.GetSubscriber().SubscribeAsync(_channel, (_, value) => OnMessage(value));
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "social.unread_signal_connect_retry");
                try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; }
                if (delay < TimeSpan.FromSeconds(30)) delay *= 2;
            }
        }
    }

    // Fire-and-forget: the send path never waits on Redis (CommandFlags.FireAndForget returns at once, nothing is awaited), so a slow
    // or dead Redis cannot hold a chat send. A message lost here is bounded by the cache TTL.
    public void Publish(IReadOnlyCollection<Guid> users)
    {
        if (users.Count == 0) return;
        var send = SendOverride;
        var redis = _redis;
        if (send is null && redis is not { IsConnected: true }) return;
        foreach (var message in UnreadSignalMessage.EncodeChunks(_origin, users)) // batch-loop: ceil(users / 500) messages
        {
            try
            {
                if (send is not null) send(message);
                else _ = redis!.GetSubscriber().PublishAsync(_channel, message, CommandFlags.FireAndForget);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "social.unread_signal_publish_failed");
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop?.Cancel();
        if (ReferenceEquals(ChatUnreadCache.Signal, this)) ChatUnreadCache.Signal = null;
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _stop?.Cancel();
        if (_redis is not null) await _redis.CloseAsync();
    }
}
