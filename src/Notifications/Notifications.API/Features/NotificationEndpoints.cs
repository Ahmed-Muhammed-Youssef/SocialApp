using Notifications.API.Delivery.Channels.SignalR;
using Notifications.API.Features.Inbox;
using Notifications.API.Features.Push;

namespace Notifications.API.Features;

/// <summary>
/// Registers all notification endpoints and SignalR hubs with the application.
/// </summary>
public static class NotificationEndpoints
{
    public static void MapNotificationEndpoints(this WebApplication app)
    {
        app.MapPushNotification();
        app.MapListNotifications();
        app.MapMarkNotificationRead();
        app.MapMarkAllNotificationsRead();
        app.MapGetUnreadCount();

        app.MapHub<NotificationsHub>("/hubs/notifications");
    }
}
