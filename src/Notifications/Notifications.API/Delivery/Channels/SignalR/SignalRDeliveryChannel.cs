using Microsoft.AspNetCore.SignalR;
using Notifications.API.Features.Inbox;

namespace Notifications.API.Delivery.Channels.SignalR;

/// <summary>Delivers a notification to the recipients' open SignalR connections.</summary>
public sealed class SignalRDeliveryChannel(IHubContext<NotificationsHub, INotificationsClient> hubContext) : IDeliveryChannel
{
    /// <summary>Stored in <see cref="NotificationDelivery.Channel"/>; existing rows use it, so it must never change.</summary>
    public const string ChannelName = "signalr";

    public string Name => ChannelName;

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
