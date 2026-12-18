using Microsoft.AspNetCore.SignalR;
using Notifications.API.Features.Inbox;
using Notifications.API.Features.Push;
using Notifications.API.Delivery.Channels;
using Notifications.API.Delivery.Channels.SignalR;
using Notifications.API.Delivery.Worker;
using Notifications.API.Test.Infrastructure;
using NSubstitute;

namespace Notifications.API.Test.Delivery.Channels.SignalR;

/// <summary>Unit tests for <see cref="SignalRDeliveryChannel"/> against a substituted hub context.</summary>
public sealed class SignalRDeliveryChannelTests
{
    private static readonly DeliveryContext Context = new() { DeliveryId = Guid.CreateVersion7(), Attempt = 1 };

    private static DeliveryMessage CreateMessage() => new()
    {
        NotificationId = Guid.CreateVersion7(),
        Type = "direct-message",
        Title = "John Doe sent a message",
        Body = "Hey there!",
        Data = "{\"messageId\": 42}",
        CreatedAt = DateTimeOffset.UtcNow,
        RecipientIds = ["user-1", "user-2"],
    };

    [Fact]
    public async Task DeliverAsync_SendsNotificationToRecipients_AndReturnsDelivered()
    {
        var hubContext = Substitute.For<IHubContext<NotificationsHub, INotificationsClient>>();
        var client = Substitute.For<INotificationsClient>();
        hubContext.Clients.Users(Arg.Any<IReadOnlyList<string>>()).Returns(client);
        var channel = new SignalRDeliveryChannel(hubContext);
        DeliveryMessage message = CreateMessage();

        DeliveryResult result = await channel.DeliverAsync(message, Context, TestContext.Current.CancellationToken);

        Assert.IsType<DeliveryResult.Delivered>(result);
        hubContext.Clients.Received(1).Users(Arg.Is<IReadOnlyList<string>>(ids => ids.SequenceEqual(message.RecipientIds)));
        await client.Received(1).ReceiveNotification(Arg.Is<NotificationResponse>(n =>
            n.Id == message.NotificationId &&
            n.Type == message.Type &&
            n.Title == message.Title &&
            n.Body == message.Body &&
            n.Data == message.Data &&
            n.CreatedAt == message.CreatedAt &&
            n.ReadAt == null));
    }

    [Fact]
    public async Task DeliverAsync_LetsHubExceptionPropagate()
    {
        var channel = new SignalRDeliveryChannel(new ThrowingHubContext());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => channel.DeliverAsync(CreateMessage(), Context, TestContext.Current.CancellationToken));
    }
}
