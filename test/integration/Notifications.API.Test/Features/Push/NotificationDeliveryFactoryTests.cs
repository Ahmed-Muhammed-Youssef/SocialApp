using Notifications.API.Delivery.Channels;
using Notifications.API.Delivery.Channels.SignalR;
using Notifications.API.Delivery.Worker;
using Notifications.API.Data.Entities;
using Notifications.API.Features.Push;
using NSubstitute;

namespace Notifications.API.Test.Features.Push;

/// <summary>Unit tests for <see cref="NotificationDeliveryFactory"/>, using substituted channels.</summary>
public sealed class NotificationDeliveryFactoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 15, 10, 30, 0, TimeSpan.Zero);

    private static readonly Notification Notification = new()
    {
        Source = "social-api",
        EventId = "evt-1",
        Type = "direct-message",
        Title = "Hello",
        CreatedAt = Now,
    };

    private static IDeliveryChannel MakeChannel(string name, TimeSpan? timeToLive = null)
    {
        var channel = Substitute.For<IDeliveryChannel>();
        channel.Name.Returns(name);
        channel.Policy.Returns(new DeliveryPolicy { TimeToLive = timeToLive, MaxAttempts = 3 });
        return channel;
    }

    [Fact]
    public void CreateFor_ShouldCreateOnePendingRowPerChannel()
    {
        // Arrange
        var factory = new NotificationDeliveryFactory([MakeChannel("signalr"), MakeChannel("email")]);

        // Act
        List<NotificationDelivery> deliveries = factory.CreateFor(Notification, Now);

        // Assert
        Assert.Equal(["signalr", "email"], deliveries.Select(d => d.Channel));
        Assert.All(deliveries, d =>
        {
            Assert.Equal(Notification.Id, d.NotificationId);
            Assert.Equal(DeliveryStatus.Pending, d.Status);
            Assert.Equal(0, d.Attempts);
            Assert.Equal(Now, d.CreatedAt);
            Assert.Equal(Now, d.NextAttemptAt);
            Assert.Null(d.ProcessedAt);
            Assert.Null(d.LastError);
        });
    }

    [Fact]
    public void CreateFor_ShouldSetExpiresAt_FromChannelTimeToLive()
    {
        // Arrange
        var factory = new NotificationDeliveryFactory([MakeChannel("signalr", TimeSpan.FromMinutes(5))]);

        // Act
        NotificationDelivery delivery = Assert.Single(factory.CreateFor(Notification, Now));

        // Assert
        Assert.Equal(Now.AddMinutes(5), delivery.ExpiresAt);
    }

    [Fact]
    public void CreateFor_ShouldLeaveExpiresAtNull_WhenTimeToLiveIsNull()
    {
        // Arrange — a null TTL means "never expires"; `now + null` is null (lifted operator)
        var factory = new NotificationDeliveryFactory([MakeChannel("email", timeToLive: null)]);

        // Act
        NotificationDelivery delivery = Assert.Single(factory.CreateFor(Notification, Now));

        // Assert
        Assert.Null(delivery.ExpiresAt);
    }

    [Fact]
    public void CreateFor_ShouldReturnNoRows_WhenNoChannelsRegistered()
    {
        // Arrange
        var factory = new NotificationDeliveryFactory([]);

        // Act
        List<NotificationDelivery> deliveries = factory.CreateFor(Notification, Now);

        // Assert
        Assert.Empty(deliveries);
    }
}
