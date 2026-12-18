using Notifications.API.Features.Inbox;

namespace Notifications.API.Delivery.Channels.SignalR;

public interface INotificationsClient
{
    Task ReceiveNotification(NotificationResponse notification);
}
