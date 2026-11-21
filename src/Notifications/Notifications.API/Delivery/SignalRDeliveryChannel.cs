using Microsoft.AspNetCore.SignalR;
using Notifications.API.Hubs;

namespace Notifications.API.Delivery;

/// <summary>Delivers a notification to the recipients' open SignalR connections.</summary>
public sealed class SignalRDeliveryChannel(IHubContext<NotificationsHub, INotificationsClient> hubContext) : IDeliveryChannel
{
    public string Name => DeliveryChannels.SignalR;

    public DeliveryPolicy Policy { get; } = new()
    {
        TimeToLive = TimeSpan.FromMinutes(5),
        MaxAttempts = 3,
    };

    public async Task<DeliveryResult> DeliverAsync(DeliveryMessage message, DeliveryContext context, CancellationToken ct)
    {
        NotificationResponse notification = new()
        {
            Id = message.NotificationId,
            Type = message.Type,
            Title = message.Title,
            Body = message.Body,
            Data = message.Data,
            CreatedAt = message.CreatedAt,
            ReadAt = null,
        };

        await hubContext.Clients.Users(message.RecipientIds).ReceiveNotification(notification);

        return new DeliveryResult.Delivered();
    }
}
