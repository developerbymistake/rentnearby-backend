using System.Text.Json;
using Microsoft.Extensions.Logging;
using RentNearBy.Core.Interfaces;

namespace RentNearBy.Infrastructure.Services;

public sealed class FeedbackAdminMessage
{
    public Guid FeedbackId { get; set; }
}

// Best-effort: the feedback is already saved, so a RabbitMQ outage must never fail the send.
public static class FeedbackAdminPublisher
{
    public const string Queue = "feedback.admin";

    public static async Task PublishAsync(IRabbitMqPublisher publisher, FeedbackAdminMessage message, ILogger? logger = null)
    {
        try
        {
            await publisher.PublishAsync(Queue, JsonSerializer.Serialize(message));
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to publish {Queue} for feedback {FeedbackId}", Queue, message.FeedbackId);
        }
    }
}
