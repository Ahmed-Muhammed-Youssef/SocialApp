using Notifications.API.Features.Inbox;
using Notifications.API.Features.Push;
using Notifications.API.Data.Entities;

namespace Notifications.API.Test.Features.Push;

/// <summary>Unit tests for <see cref="NotificationFactory"/>. Pure: no database, no clock.</summary>
public sealed class NotificationFactoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 15, 10, 30, 0, TimeSpan.Zero);

    private readonly NotificationFactory _factory = new();

    private static PushNotificationRequest MakeRequest(params string[] recipientIds) => new()
    {
        Source = "social-api",
        EventId = "evt-1",
        Type = "direct-message",
        Title = "John Doe sent a message",
        Body = "Hey there!",
        Data = "{\"messageId\": 42}",
        RecipientIds = [.. recipientIds],
    };

    [Fact]
    public void Create_ShouldMapRequestFields()
    {
        // Arrange
        PushNotificationRequest request = MakeRequest("user-1");

        // Act
        Notification notification = _factory.Create(request, Now);

        // Assert
        Assert.Equal(request.Source, notification.Source);
        Assert.Equal(request.EventId, notification.EventId);
        Assert.Equal(request.Type, notification.Type);
        Assert.Equal(request.Title, notification.Title);
        Assert.Equal(request.Body, notification.Body);
        Assert.Equal(request.Data, notification.Data);
        Assert.Equal(Now, notification.CreatedAt);

        UserNotification recipient = Assert.Single(notification.Recipients);
        Assert.Equal("user-1", recipient.RecipientId);
        Assert.Equal(Now, recipient.CreatedAt);
    }

    [Fact]
    public void Create_ShouldDeduplicateRecipients()
    {
        // Arrange
        PushNotificationRequest request = MakeRequest("user-1", "user-1", "user-2");

        // Act
        Notification notification = _factory.Create(request, Now);

        // Assert
        Assert.Equal(["user-1", "user-2"], notification.Recipients.Select(r => r.RecipientId));
    }
}
