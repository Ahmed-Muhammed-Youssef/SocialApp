using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Notifications.API.Delivery.Channels.SignalR;

[Authorize]
public sealed class NotificationsHub : Hub<INotificationsClient>
{
}
