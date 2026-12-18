using Notifications.API.Delivery.Channels;

namespace Notifications.API.Features.Push;

/// <summary>
/// Builds one Pending delivery per registered channel for a notification, applying each channel's policy (expiry).
/// Works for new and existing notifications alike (e.g. backfilling a newly added channel).
/// </summary>
public sealed class NotificationDeliveryFactory(IEnumerable<IDeliveryChannel> channels)
{
    // No channels registered means an inbox-only notification with no deliveries.
    public List<NotificationDelivery> CreateFor(Notification notification, DateTimeOffset now) => channels
        .Select(channel => new NotificationDelivery
        {
            NotificationId = notification.Id,
            Channel = channel.Name,
            CreatedAt = now,
            NextAttemptAt = now,
            ExpiresAt = now + channel.Policy.TimeToLive,
        })
        .ToList();
}
