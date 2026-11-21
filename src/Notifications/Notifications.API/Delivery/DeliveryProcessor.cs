using System.Diagnostics;

namespace Notifications.API.Delivery;

/// <summary>Processes one batch of due deliveries: sends each through its channel and records the outcome on its row.</summary>
public sealed class DeliveryProcessor(
    NotificationsDbContext db,
    IEnumerable<IDeliveryChannel> channels,
    ILogger<DeliveryProcessor> logger)
{
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(10);

    /// <summary>Processes up to <paramref name="batchSize"/> due deliveries, oldest first, and returns how many it processed.</summary>
    public async Task<int> ProcessBatchAsync(int batchSize, CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;

        List<NotificationDelivery> deliveries = await db.NotificationDeliveries
            .Include(d => d.Notification!)
            .ThenInclude(n => n.Recipients)
            .Where(d => d.Status == DeliveryStatus.Pending && d.NextAttemptAt <= now)
            .OrderBy(d => d.NextAttemptAt)
            .Take(batchSize)
            .ToListAsync(ct);

        foreach (NotificationDelivery delivery in deliveries)
        {
            await ProcessAsync(delivery, ct);
            await db.SaveChangesAsync(ct);
        }

        return deliveries.Count;
    }

    private async Task ProcessAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        if (delivery.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            Finish(delivery, DeliveryStatus.Expired);
            return;
        }

        IDeliveryChannel? channel = channels.FirstOrDefault(c => c.Name == delivery.Channel);
        if (channel is null)
        {
            logger.LogError("Delivery {DeliveryId} uses channel {Channel}, which is not registered", delivery.Id, delivery.Channel);
            delivery.LastError = $"No channel named '{delivery.Channel}' is registered.";
            Finish(delivery, DeliveryStatus.Failed);
            return;
        }

        Notification notification = delivery.Notification!;
        DeliveryMessage message = new()
        {
            NotificationId = notification.Id,
            Type = notification.Type,
            Title = notification.Title,
            Body = notification.Body,
            Data = notification.Data,
            CreatedAt = notification.CreatedAt,
            RecipientIds = notification.Recipients.Select(r => r.RecipientId).ToList(),
        };
        DeliveryContext context = new() { DeliveryId = delivery.Id, Attempt = delivery.Attempts + 1 };

        DeliveryResult result;
        try
        {
            result = await channel.DeliverAsync(message, context, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Delivery {DeliveryId} through {Channel} threw on attempt {Attempt}", delivery.Id, delivery.Channel, context.Attempt);
            result = new DeliveryResult.RetryLater(ex.Message);
        }

        switch (result)
        {
            case DeliveryResult.Delivered:
                Finish(delivery, DeliveryStatus.Delivered);
                break;

            case DeliveryResult.GiveUp giveUp:
                delivery.Attempts++;
                delivery.LastError = Truncate(giveUp.Error);
                Finish(delivery, DeliveryStatus.Failed);
                break;

            case DeliveryResult.RetryLater retry:
                delivery.Attempts++;
                delivery.LastError = Truncate(retry.Error);
                if (delivery.Attempts >= channel.Policy.MaxAttempts)
                {
                    Finish(delivery, DeliveryStatus.Failed);
                }
                else
                {
                    delivery.NextAttemptAt = DateTimeOffset.UtcNow + (retry.RetryAfter ?? Backoff(delivery.Attempts));
                }
                break;

            default:
                throw new UnreachableException($"Unknown delivery result {result.GetType().Name}.");
        }
    }

    /// <summary>Moves the delivery to a final status.</summary>
    private static void Finish(NotificationDelivery delivery, DeliveryStatus status)
    {
        delivery.Status = status;
        delivery.ProcessedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Exponential backoff: 5 s after the first failure, doubling each time, capped at 10 minutes.</summary>
    private static TimeSpan Backoff(int attempts)
    {
        double seconds = BaseRetryDelay.TotalSeconds * Math.Pow(2, attempts - 1);
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxRetryDelay.TotalSeconds));
    }

    private static string Truncate(string error) =>
        error.Length <= NotificationLimits.DeliveryErrorMaxLength ? error : error[..NotificationLimits.DeliveryErrorMaxLength];
}
