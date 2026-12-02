using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RentNearBy.Core.Interfaces;
using StackExchange.Redis;

namespace RentNearBy.Infrastructure.Services;

public class BroadcastWorkerService : BackgroundService
{
    public const string QueueName = "broadcast.notification";

    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly IFcmService _fcmService;
    private readonly ILogger<BroadcastWorkerService> _logger;
    private readonly ConnectionFactory _factory;
    private readonly IRabbitMqPublisher _publisher;
    private readonly IConnectionMultiplexer? _redis;

    public BroadcastWorkerService(
        IServiceScopeFactory serviceScopeFactory,
        IFcmService fcmService,
        IConfiguration configuration,
        ILogger<BroadcastWorkerService> logger,
        IRabbitMqPublisher publisher,
        IConnectionMultiplexer? redis = null)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _fcmService          = fcmService;
        _logger              = logger;
        _publisher           = publisher;
        _redis               = redis;
        _factory             = new ConnectionFactory { Uri = new Uri(RabbitMqUrl.Build(configuration)) };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("BroadcastWorkerService starting");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _factory.CreateConnectionAsync(stoppingToken);
                await using var channel   = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                await channel.QueueDeclareAsync(
                    queue:      QueueName,
                    durable:    true,
                    exclusive:  false,
                    autoDelete: false,
                    arguments:  null,
                    cancellationToken: stoppingToken);

                await channel.BasicQosAsync(
                    prefetchSize:  0,
                    prefetchCount: 10,
                    global:        false,
                    cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, ea) =>
                {
                    try
                    {
                        var body = Encoding.UTF8.GetString(ea.Body.ToArray());
                        var msg  = JsonSerializer.Deserialize<BroadcastMessage>(body,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                        if (msg != null)
                            await ProcessBatchAsync(msg);

                        await channel.BasicAckAsync(ea.DeliveryTag, multiple: false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "BroadcastWorker: error processing message — nacking");
                        await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: RequeueOnFailure(ea.Redelivered));
                    }
                };

                await channel.BasicConsumeAsync(
                    queue:    QueueName,
                    autoAck:  false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                _logger.LogInformation("BroadcastWorkerService consuming queue '{Queue}'", QueueName);

                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "BroadcastWorkerService connection lost, reconnecting in 5 seconds");
                await Task.Delay(5000, stoppingToken);
            }
        }

        _logger.LogInformation("BroadcastWorkerService stopped");
    }

    private async Task ProcessBatchAsync(BroadcastMessage msg)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var unitOfWork  = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await ProcessBatchAsync(msg, unitOfWork, _fcmService, _logger, _publisher, _redis?.GetDatabase());
    }

    public const int PageMax = 5000;
    internal static readonly TimeSpan ClaimTtl = TimeSpan.FromHours(1);

    // Only a handed-off page ("2": next page published) is dropped on redelivery; a page that died earlier is done again.
    internal const string ClaimStarted = "1";
    internal const string ClaimHandedOff = "2";

    public static string ClaimKey(Guid broadcastId, Guid? afterUserId)
        => $"bc:{broadcastId:N}:{(afterUserId ?? Guid.Empty):N}";

    internal static bool RequeueOnFailure(bool redelivered) => !redelivered;

    // Keyset page by user id; a full page publishes the next page before this one is acked.
    internal static async Task ProcessBatchAsync(
        BroadcastMessage msg, IUnitOfWork unitOfWork, IFcmService fcmService, ILogger logger,
        IRabbitMqPublisher publisher, IDatabase? redis)
    {
        if (msg.BroadcastId == Guid.Empty && msg.Offset > 0)
        {
            logger.LogInformation("BroadcastWorker: legacy offset page {Offset} ignored", msg.Offset);
            return;
        }

        var broadcastId = msg.BroadcastId == Guid.Empty ? Guid.NewGuid() : msg.BroadcastId;
        var limit = msg.Limit is > 0 and <= PageMax ? msg.Limit : PageMax;
        var claimKey = ClaimKey(broadcastId, msg.AfterUserId);

        if (redis != null)
        {
            var handedOff = false;
            try
            {
                handedOff = !await redis.StringSetAsync(claimKey, ClaimStarted, ClaimTtl, When.NotExists)
                    && await redis.StringGetAsync(claimKey) == ClaimHandedOff;
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
            }
            if (handedOff)
            {
                logger.LogInformation("BroadcastWorker: page {Broadcast}/{After} already handled", broadcastId, msg.AfterUserId);
                return;
            }
        }

        var userIds = await unitOfWork.DeviceTokens.GetValidTokenUserIdsAfterAsync(msg.AfterUserId, limit);

        if (userIds.Count == limit)
        {
            var next = new BroadcastMessage
            {
                Title = msg.Title,
                Body = msg.Body,
                Limit = limit,
                BroadcastId = broadcastId,
                AfterUserId = userIds[^1],
            };
            await publisher.PublishAsync(QueueName, JsonSerializer.Serialize(next));
        }

        if (redis != null)
        {
            try { await redis.StringSetAsync(claimKey, ClaimHandedOff, ClaimTtl); }
            catch (Exception ex) when (ex is RedisException or TimeoutException) { }
        }

        if (userIds.Count == 0)
        {
            logger.LogInformation("BroadcastWorker: no users after {After}", msg.AfterUserId);
            return;
        }

        var rows = await unitOfWork.DeviceTokens.GetValidByUserIdsAsync(userIds);
        var specs = rows
            .Select(r => new FcmMessageSpec(r.Token, msg.Title, msg.Body,
                new Dictionary<string, string> { ["notification_type"] = "broadcast" }, Tag: null))
            .ToList();

        IReadOnlyList<FcmSendOutcome>? outcomes = null;
        if (specs.Count > 0)
        {
            try
            {
                outcomes = await fcmService.SendEachAsync(specs);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "BroadcastWorker: FCM batch send failed after {After}", msg.AfterUserId);
            }
        }

        var (sent, failed, invalidTokens) = Tally(specs, outcomes);

        if (invalidTokens.Count > 0)
            await unitOfWork.DeviceTokens.MarkInvalidManyAsync(invalidTokens);

        logger.LogInformation(
            "BroadcastWorker: page after={After} done, users={Users}, sent={Sent}, failed={Failed}",
            msg.AfterUserId, userIds.Count, sent, failed);
    }

    // outcomes null = the whole send threw: every spec failed, nothing is proof of a dead token.
    internal static (int Sent, int Failed, IReadOnlyList<string> InvalidTokens) Tally(
        IReadOnlyList<FcmMessageSpec> specs, IReadOnlyList<FcmSendOutcome>? outcomes)
    {
        if (outcomes == null) return (0, specs.Count, []);

        var sent = 0;
        var failed = 0;
        var invalid = new List<string>();
        var seen = new HashSet<string>();
        for (var i = 0; i < specs.Count; i++)
        {
            switch (outcomes[i])
            {
                case FcmSendOutcome.Sent:
                    sent++;
                    break;
                case FcmSendOutcome.InvalidToken:
                    failed++;
                    if (seen.Add(specs[i].Token)) invalid.Add(specs[i].Token);
                    break;
                default:
                    failed++;
                    break;
            }
        }
        return (sent, failed, invalid);
    }
}
