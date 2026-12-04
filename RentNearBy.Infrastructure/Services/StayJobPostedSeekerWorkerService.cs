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

// Push-only fan-out (no NotificationEvent row) to every active Seeker. The SeekerPushedAt claim and the push pages commit in
// one transaction, so a crash or a database error loses neither and a redelivered message is a no-op. No FCM here: the push
// pipeline sends the pages (retry ladder, tokens looked up at send). A failing job is requeued with a growing pause and given
// up after a limit (SeekerPushRetry), so one bad job cannot block every later one.
public class StayJobPostedSeekerWorkerService : BackgroundService
{
    private const string QueueName = StayJobPostedPublisher.SeekerQueue;
    public const int RequeueDelayMs = 5000;
    // Failures per job since this process started (one consumer, prefetch 1).
    private readonly SeekerPushRetry _retry = new();

    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ILogger<StayJobPostedSeekerWorkerService> _logger;
    private readonly ConnectionFactory _factory;

    public StayJobPostedSeekerWorkerService(
        IServiceScopeFactory serviceScopeFactory,
        IConfiguration configuration,
        ILogger<StayJobPostedSeekerWorkerService> logger)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _logger = logger;

        _factory = new ConnectionFactory { Uri = new Uri(RabbitMqUrl.Build(configuration)) };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("StayJobPostedSeekerWorkerService starting");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _factory.CreateConnectionAsync(stoppingToken);
                await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                // arguments: null — must match what the shared RabbitMqPublisher.PublishAsync
                // declares with (it has no way to pass custom queue arguments), or RabbitMQ
                // rejects the mismatched redeclare with a 406 and every publish silently fails.
                // No DLQ: a failed message goes back to the queue after a pause.
                await channel.QueueDeclareAsync(
                    queue: QueueName,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: stoppingToken);

                // One message = one whole fan-out.
                await channel.BasicQosAsync(
                    prefetchSize: 0,
                    prefetchCount: 1,
                    global: false,
                    cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, ea) =>
                {
                    StayJobPostedMessage? msg = null;
                    try
                    {
                        msg = JsonSerializer.Deserialize<StayJobPostedMessage>(Encoding.UTF8.GetString(ea.Body.Span),
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    }
                    catch (JsonException ex)
                    {
                        _logger.LogError(ex, "StayJobPostedSeekerWorker: unreadable message, dropping");
                    }

                    try
                    {
                        if (msg != null)
                        {
                            await ProcessMessageAsync(msg, stoppingToken);
                            _retry.Forget(msg.JobId);
                        }

                        await channel.BasicAckAsync(ea.DeliveryTag, multiple: false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        if (_retry.Failed(msg?.JobId ?? Guid.Empty, ex) is { } pause)
                        {
                            _logger.LogError(ex, "StayJobPostedSeekerWorker: job {JobId} failed, requeued in {Delay} ms", msg?.JobId, pause);
                            await Task.Delay(pause, stoppingToken);
                            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true);
                        }
                        else
                        {
                            // The claim rolled back with the transaction: SeekerPushedAt stays empty for this job.
                            _logger.LogCritical(ex, "StayJobPostedSeekerWorker: job {JobId} given up, no seeker push was queued", msg?.JobId);
                            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false);
                        }
                    }
                };

                await channel.BasicConsumeAsync(
                    queue: QueueName,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                _logger.LogInformation("StayJobPostedSeekerWorkerService consuming queue '{Queue}'", QueueName);

                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "StayJobPostedSeekerWorkerService connection lost, reconnecting in 5 seconds");
                await Task.Delay(5000, stoppingToken);
            }
        }

        _logger.LogInformation("StayJobPostedSeekerWorkerService stopped");
    }

    private async Task ProcessMessageAsync(StayJobPostedMessage msg, CancellationToken ct)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var claimed = await db.StayJobs
            .Where(j => j.Id == msg.JobId && j.SeekerPushedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.SeekerPushedAt, DateTime.UtcNow), ct);
        if (claimed == 0)
        {
            _logger.LogInformation("StayJobPostedSeekerWorker: job {JobId} already pushed or missing, skipping", msg.JobId);
            return;
        }

        var info = await (
            from j in db.StayJobs.AsNoTracking()
            join s in db.StayListings on j.StayListingId equals s.Id
            where j.Id == msg.JobId
            select new
            {
                j.Status,
                RoleName = j.Role.Name,
                StayName = s.Name,
                CityName = s.City != null ? s.City.Name : null,
                DistrictName = s.District != null ? s.District.Name : null,
                IsPublic = s.Status == StayStatuses.Approved && !s.IsDeleted && s.User.IsActive,
            }).FirstOrDefaultAsync(ct);

        if (info == null || info.Status != StayJobStatuses.Active || !info.IsPublic)
        {
            // The claim is kept: a job that is not public is never announced.
            await tx.CommitAsync(ct);
            _logger.LogInformation("StayJobPostedSeekerWorker: job {JobId} not public, skipping push", msg.JobId);
            return;
        }

        var (title, body) = Text(info.RoleName, info.StayName, info.CityName ?? info.DistrictName);
        var destination = Destination(msg.JobId);
        var pages = await PushFanOut.StageNewJobAsync(db, msg.JobId, title, body, destination.ActionRoute, destination.ActionArgumentsJson, ct);
        await tx.CommitAsync(ct);
        scope.ServiceProvider.GetService<IOutboxSignal>()?.Wake();

        _logger.LogInformation("StayJobPostedSeekerWorker: job {JobId} queued as {Pages} push pages", msg.JobId, pages);
    }

    public static (string Title, string Body) Text(string roleName, string? stayName, string? place)
        => ("New job near stays", string.IsNullOrWhiteSpace(place)
            ? $"{roleName} at {stayName ?? "a stay"}"
            : $"{roleName} at {stayName ?? "a stay"}, {place}");

    public static NotificationDestination Destination(Guid jobId)
        => new(UserNotificationRoutes.JobDetail, JsonSerializer.Serialize(new { id = jobId }));
}

// Pure part of the retry rule. A transient database error (outage, deadlock, lost connection) gets a long run of attempts
// (about eight hours at the 60 s cap); any other error is given up after a few minutes.
public sealed class SeekerPushRetry
{
    public const int MaxAttempts = 8, MaxTransientAttempts = 480, MaxDelayMs = 60_000;

    private readonly Dictionary<Guid, int> _failures = new();

    // The pause before the requeue, or null when the job is given up.
    public int? Failed(Guid jobId, Exception ex)
    {
        var attempt = _failures.GetValueOrDefault(jobId) + 1;
        if (attempt >= (IsTransient(ex) ? MaxTransientAttempts : MaxAttempts))
        {
            _failures.Remove(jobId);
            return null;
        }
        _failures[jobId] = attempt;
        return DelayMs(attempt);
    }

    public void Forget(Guid jobId) => _failures.Remove(jobId);

    // 5 s, 10 s, 20 s, 40 s, then 60 s.
    public static int DelayMs(int attempt)
        => (int)Math.Min(MaxDelayMs, StayJobPostedSeekerWorkerService.RequeueDelayMs * (1L << Math.Clamp(attempt - 1, 0, 10)));

    // EF wraps a transient database error, so the inner exceptions are looked at too.
    public static bool IsTransient(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
            if (ex is TimeoutException or System.IO.IOException or System.Net.Sockets.SocketException
                || ex is System.Data.Common.DbException { IsTransient: true })
                return true;
        return false;
    }
}

