using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services;

// Structural copy of PlanPurchaseAdminWorkerService: admin-only FCM for a new feedback.
public class FeedbackAdminWorkerService : BackgroundService
{
    public const string Title = "New feedback";
    public const int PreviewMax = 120;
    private const string QueueName = FeedbackAdminPublisher.Queue;

    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly IFcmService _fcmService;
    private readonly ILogger<FeedbackAdminWorkerService> _logger;
    private readonly ConnectionFactory _factory;

    public FeedbackAdminWorkerService(
        IServiceScopeFactory serviceScopeFactory,
        IFcmService fcmService,
        IConfiguration configuration,
        ILogger<FeedbackAdminWorkerService> logger)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _fcmService = fcmService;
        _logger = logger;

        _factory = new ConnectionFactory { Uri = new Uri(RabbitMqUrl.Build(configuration)) };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("FeedbackAdminWorkerService starting");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _factory.CreateConnectionAsync(stoppingToken);
                await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                // arguments: null — must match what the shared RabbitMqPublisher.PublishAsync
                // declares with, or RabbitMQ rejects the mismatched redeclare with a 406 and every
                // publish silently fails. No DLQ.
                await channel.QueueDeclareAsync(
                    queue: QueueName,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: stoppingToken);

                await channel.BasicQosAsync(
                    prefetchSize: 0,
                    prefetchCount: 10,
                    global: false,
                    cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, ea) =>
                {
                    try
                    {
                        var body = Encoding.UTF8.GetString(ea.Body.ToArray());
                        var msg = JsonSerializer.Deserialize<FeedbackAdminMessage>(body,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                        if (msg != null)
                            await ProcessMessageAsync(msg);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "FeedbackAdminWorkerService: error processing message");
                    }
                    finally
                    {
                        await channel.BasicAckAsync(ea.DeliveryTag, multiple: false);
                    }
                };

                await channel.BasicConsumeAsync(
                    queue: QueueName,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                _logger.LogInformation("FeedbackAdminWorkerService consuming queue '{Queue}'", QueueName);

                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FeedbackAdminWorkerService connection lost, reconnecting in 5 seconds");
                await Task.Delay(5000, stoppingToken);
            }
        }

        _logger.LogInformation("FeedbackAdminWorkerService stopped");
    }

    public static string Body(string? name, string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length > PreviewMax)
        {
            var cut = char.IsHighSurrogate(line[PreviewMax - 1]) ? PreviewMax - 1 : PreviewMax;
            line = line[..cut].TrimEnd() + "...";
        }
        return $"{(string.IsNullOrWhiteSpace(name) ? "A traveller" : name.Trim())}: {line}";
    }

    public static NotificationDestination Destination(Guid feedbackId)
        => new(AdminNotificationRoutes.Feedback, JsonSerializer.Serialize(new { feedbackId }));

    private async Task ProcessMessageAsync(FeedbackAdminMessage msg)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        var row = await db.Set<Core.Entities.UserFeedback>().AsNoTracking()
            .Where(f => f.Id == msg.FeedbackId)
            .Select(f => new { f.Text, Name = db.Users.Where(u => u.Id == f.UserId).Select(u => u.Name).FirstOrDefault() })
            .FirstOrDefaultAsync();
        if (row == null)
        {
            _logger.LogInformation("FeedbackAdminWorker: feedback {FeedbackId} no longer exists, skipping push", msg.FeedbackId);
            return;
        }

        var body = Body(row.Name, row.Text);
        var wire = NotificationTypes.ToWireValue(NotificationTypes.FeedbackReceived);
        var destination = Destination(msg.FeedbackId);

        var adminTokens = (await unitOfWork.AdminDeviceTokens.GetAllValidAsync()).ToList();
        foreach (var token in adminTokens)
        {
            try
            {
                var ok = await _fcmService.SendAsync(token.Token, Title, body, wire, destination);
                if (!ok) await unitOfWork.AdminDeviceTokens.MarkInvalidAsync(token.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FCM send failed for admin token, feedback {FeedbackId}", msg.FeedbackId);
            }
        }

        await unitOfWork.SaveChangesAsync();
    }
}
