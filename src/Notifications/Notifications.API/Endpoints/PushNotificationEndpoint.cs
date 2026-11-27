using Microsoft.AspNetCore.SignalR;
using Notifications.API.Factories;
using Notifications.API.Hubs;
using Npgsql;

namespace Notifications.API.Endpoints;

public static class PushNotificationEndpoint
{
    public static RouteHandlerBuilder MapPushNotification(this IEndpointRouteBuilder endpoints)
    {
        return endpoints.MapPost("/internal/notifications", HandleAsync)
            .AllowAnonymous()
            .AddEndpointFilter<ValidationFilter<PushNotificationRequest>>()
            .WithName("Push")
            .Produces(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status200OK)
            .ProducesValidationProblem();
    }

    public static async Task<Results<Created, Ok>> HandleAsync(
        PushNotificationRequest request,
        NotificationsDbContext db,
        NotificationFactory notificationFactory,
        NotificationDeliveryFactory deliveryFactory,
        IHubContext<NotificationsHub, INotificationsClient> hubContext,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        // Idempotency: a repeated (source, event_id) is ignored
        if (await db.Notifications.AnyAsync(n => n.Source == request.Source && n.EventId == request.EventId, ct))
        {
            return TypedResults.Ok();
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;

        Notification notification = notificationFactory.Create(request, now);
        db.Notifications.Add(notification);

        // Outbox: saved by the same SaveChangesAsync (one transaction) as the notification.
        db.NotificationDeliveries.AddRange(deliveryFactory.CreateFor(notification, now));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return TypedResults.Ok();
        }

        // Fan-out to connected clients in real-time (removed in Step 7, when the worker delivers instead)
        var recipientIds = notification.Recipients.Select(r => r.RecipientId).ToList();
        var notificationDto = new NotificationResponse
        {
            Id = notification.Id,
            Type = notification.Type,
            Title = notification.Title,
            Body = notification.Body,
            Data = notification.Data,
            CreatedAt = notification.CreatedAt,
            ReadAt = null,
        };

        try
        {
            await hubContext.Clients.Users(recipientIds)
                .ReceiveNotification(notificationDto);
        }
        catch (Exception ex)
        {
            ILogger logger = loggerFactory.CreateLogger("Notifications.API.Endpoints.Push");
            logger.LogError(
                ex,
                "Notification {NotificationId} ({Source}/{EventId}) was saved but the live push failed",
                notification.Id,
                notification.Source,
                notification.EventId);
        }

        return TypedResults.Created();
    }
}
