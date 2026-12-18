using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Notifications.API.Features.Inbox;
using Notifications.API.Features.Push;
using Notifications.API.Data;
using Notifications.API.Delivery.Channels;
using Notifications.API.Delivery.Channels.SignalR;
using Notifications.API.Delivery.Worker;
using Notifications.API.Data.Entities;
using NSubstitute;

namespace Notifications.API.Test.Features.Push;

/// <summary>
/// Fast unit tests for <see cref="PushNotificationEndpoint.HandleAsync"/>.
/// Tests DB persistence, outbox queueing, and worker wake-up signaling with NO Docker needed.
/// </summary>
public sealed class PushNotificationHandlerUnitTests : IAsyncDisposable
{
    private readonly NotificationsDbContext _db;
    private readonly NotificationFactory _notificationFactory;
    private readonly NotificationDeliveryFactory _deliveryFactory;
    private readonly DeliverySignal _signal = new();

    public PushNotificationHandlerUnitTests()
    {
        var options = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseInMemoryDatabase(databaseName: $"UnitTestsDb_{Guid.NewGuid():N}")
            .Options;

        _db = new NotificationsDbContext(options);

        var hubContext = Substitute.For<IHubContext<NotificationsHub, INotificationsClient>>();
        _notificationFactory = new NotificationFactory();
        _deliveryFactory = new NotificationDeliveryFactory([new SignalRDeliveryChannel(hubContext)]);
    }

    private Task<Results<Created, Ok>> PushAsync(PushNotificationRequest request) =>
        PushNotificationEndpoint.HandleAsync(
            request, _db, _notificationFactory, _deliveryFactory, _signal,
            TestContext.Current.CancellationToken);

    [Fact]
    public async Task HandleAsync_ShouldPersistNotification_QueueDelivery_AndNotifyWorker()
    {
        // Arrange
        var request = new PushNotificationRequest
        {
            Source = "social-api",
            EventId = $"evt-{Guid.NewGuid():N}",
            Type = "direct-message",
            Title = "John Doe sent a message",
            Body = "Hey there!",
            Data = "{\"messageId\": 42}",
            RecipientIds = ["user-1", "user-2"],
        };

        // Act
        Results<Created, Ok> result = await PushAsync(request);

        // Assert 1: Result is 201 Created
        Assert.IsType<Created>(result.Result);

        // Assert 2: Database contains the Notification and UserNotification rows
        var saved = await _db.Notifications
            .Include(n => n.Recipients)
            .FirstOrDefaultAsync(n => n.EventId == request.EventId, TestContext.Current.CancellationToken);

        Assert.NotNull(saved);
        Assert.Equal(2, saved.Recipients.Count);

        // Assert 3: Pending outbox delivery row was queued in the same transaction
        NotificationDelivery delivery = Assert.Single(
            await _db.NotificationDeliveries
                .Where(d => d.NotificationId == saved.Id)
                .ToListAsync(TestContext.Current.CancellationToken));

        Assert.Equal(SignalRDeliveryChannel.ChannelName, delivery.Channel);
        Assert.Equal(DeliveryStatus.Pending, delivery.Status);
        Assert.Equal(0, delivery.Attempts);
        Assert.Null(delivery.ProcessedAt);

        // Assert 4: DeliverySignal was notified so the worker wakes up immediately
        Assert.True(await _signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task HandleAsync_ShouldBeIdempotent_AndNotQueueOrNotifyAgain_WhenDuplicateEventReceived()
    {
        // Arrange
        var request = new PushNotificationRequest
        {
            Source = "social-api",
            EventId = "duplicate-event-id",
            Type = "friend-request",
            Title = "Friend Request",
            RecipientIds = ["user-1"],
        };

        // First call
        await PushAsync(request);
        Assert.True(await _signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken)); // drain the first wake-up

        // Act: Second call with exact same (Source, EventId)
        Results<Created, Ok> secondResult = await PushAsync(request);

        // Assert: Returns 200 Ok, did NOT create a second outbox row, and did NOT notify the delivery worker
        Assert.IsType<Ok>(secondResult.Result);
        Assert.Single(await _db.NotificationDeliveries.ToListAsync(TestContext.Current.CancellationToken));
        Assert.False(await _signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
    }

    public async ValueTask DisposeAsync()
    {
        _signal.Dispose();
        await _db.DisposeAsync();
    }
}
