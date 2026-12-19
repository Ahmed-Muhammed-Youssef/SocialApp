using Notifications.API.Delivery.Worker;
using Npgsql;

namespace Notifications.API.Features.Push;

public static class PushNotificationEndpoint
{
    public static RouteHandlerBuilder MapPushNotification(this IEndpointRouteBuilder endpoints)
    {
        return endpoints.MapPost("/internal/notifications", HandleAsync)
            .AllowAnonymous()
            .AddEndpointFilter<ApiKeyEndpointFilter>()
            .AddEndpointFilter<ValidationFilter<PushNotificationRequest>>()
            .WithName("Push")
            .Produces(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesValidationProblem();
    }

    public static async Task<Results<Created, Ok>> HandleAsync(
        PushNotificationRequest request,
        NotificationsDbContext db,
        NotificationFactory notificationFactory,
        NotificationDeliveryFactory deliveryFactory,
        DeliverySignal signal,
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

        signal.Notify();

        return TypedResults.Created();
    }
}
