namespace Notifications.API.Features.Push;

/// <summary>
/// Builds a new notification from a producer's request, with each recipient once.
/// Pure: it does not touch the database, so deciding whether to create (idempotency) stays with the caller.
/// </summary>
public sealed class NotificationFactory
{
    public Notification Create(PushNotificationRequest request, DateTimeOffset now) => new()
    {
        Source = request.Source,
        EventId = request.EventId,
        Type = request.Type,
        Title = request.Title,
        Body = request.Body,
        Data = request.Data,
        CreatedAt = now,
        Recipients = request.RecipientIds
            .Distinct()
            .Select(rid => new UserNotification
            {
                RecipientId = rid,
                CreatedAt = now,
            })
            .ToList(),
    };
}
