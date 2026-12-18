using System.Diagnostics;
using Notifications.API.Delivery.Channels;

namespace Notifications.API.Delivery.Worker;

/// <summary>Processes one batch of due deliveries: sends each through its channel and records the outcome on its row.</summary>
public sealed class DeliveryProcessor(
    NotificationsDbContext db,
    IEnumerable<IDeliveryChannel> channels,
    ILogger<DeliveryProcessor> logger) : IDeliveryProcessor
{
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, IDeliveryChannel> _channelsByName = channels.ToDictionary(c => c.Name);

    /// <summary>
    /// Claims up to <paramref name="batchSize"/> due deliveries (oldest first) for <paramref name="leaseDuration"/>,
    /// processes them, and returns how many it claimed. Rows for channels this instance doesn't register are left alone.
    /// </summary>
    public async Task<int> ProcessBatchAsync(int batchSize, TimeSpan leaseDuration, CancellationToken ct)
    {
        List<Guid> claimedIds = await ClaimAsync(batchSize, leaseDuration, ct);
        if (claimedIds.Count == 0)
        {
            return 0;
        }

        List<NotificationDelivery> deliveries = await db.NotificationDeliveries
            .Include(d => d.Notification!)
            .ThenInclude(n => n.Recipients)
            .Where(d => claimedIds.Contains(d.Id))
            .ToListAsync(ct);

        foreach (NotificationDelivery delivery in deliveries)
        {
            await ProcessAsync(delivery, ct);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex)
            {
                // e.g. the notification was deleted mid-delivery. The lease brings the row back (if it still exists).
                logger.LogError(ex, "Could not save the result of delivery {DeliveryId}; it is retried when its lease ends", delivery.Id);

                // Only this row: Clear() would also untrack the rows still waiting, and their results would never be saved.
                db.Entry(delivery).State = EntityState.Detached;
            }
        }

        return deliveries.Count;
    }

    /// <summary>
    /// Leases due rows by pushing their <see cref="NotificationDelivery.NextAttemptAt"/> forward, so no other worker sees
    /// them as due. One statement is one transaction, so the SKIP LOCKED row locks last exactly as long as the update.
    /// If this worker dies before saving a result, the row becomes due again when the lease ends (at-least-once).
    /// </summary>
    private async Task<List<Guid>> ClaimAsync(int batchSize, TimeSpan leaseDuration, CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset leaseUntil = now + leaseDuration;
        string pending = nameof(DeliveryStatus.Pending);
        string[] channelNames = [.. _channelsByName.Keys];

        // Interpolated values become SQL parameters (FormattableString), not concatenated text.
        return await db.Database.SqlQuery<Guid>($"""
            UPDATE notification_deliveries
            SET next_attempt_at = {leaseUntil}
            WHERE id IN (
                SELECT id FROM notification_deliveries
                WHERE status = {pending}
                  AND next_attempt_at <= {now}
                  AND channel = ANY({channelNames})
                ORDER BY next_attempt_at
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED)
            RETURNING id AS "Value"
            """).ToListAsync(ct);
    }

    private async Task ProcessAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        if (delivery.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            Finish(delivery, DeliveryStatus.Expired);
            return;
        }

        // Always found: the claim only returns rows for registered channels.
        IDeliveryChannel channel = _channelsByName[delivery.Channel];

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
