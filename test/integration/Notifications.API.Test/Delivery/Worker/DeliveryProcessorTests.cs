using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Notifications.API.Data;
using Notifications.API.Delivery.Channels;
using Notifications.API.Delivery.Channels.SignalR;
using Notifications.API.Delivery.Worker;
using Notifications.API.Data.Entities;
using Notifications.API.Test.Infrastructure;
using NSubstitute;
using NSubstitute.Core;
using NSubstitute.ExceptionExtensions;

namespace Notifications.API.Test.Delivery.Worker;

/// <summary>
/// Tests for <see cref="DeliveryProcessor"/> against a real Postgres database.
/// Not in the shared collection, so this class gets its own container and the table is emptied before each test.
/// </summary>
public sealed class DeliveryProcessorTests(NotificationsWebAppFactory factory)
    : NotificationsTestFixture(factory), IAsyncLifetime
{
    private const string ChannelName = "fake";
    private const int BatchSize = 50;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly string[] RecipientIds = ["user-1", "user-2"];

    private readonly IDeliveryChannel _channel = CreateChannel();

    public async ValueTask InitializeAsync()
    {
        await using AsyncServiceScope scope = Factory.Services.CreateAsyncScope();
        NotificationsDbContext db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await db.Notifications.ExecuteDeleteAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Delivered_MarksTheRowDelivered_AndSendsTheNotificationToItsRecipients()
    {
        AnyDelivery().Returns(new DeliveryResult.Delivered());
        NotificationDelivery seeded = await SeedAsync();

        int processed = await ProcessAsync();

        NotificationDelivery row = await ReloadAsync(seeded.Id);
        Assert.Equal(1, processed);
        Assert.Equal(DeliveryStatus.Delivered, row.Status);
        Assert.NotNull(row.ProcessedAt);
        Assert.Equal(0, row.Attempts);
        await _channel.Received(1).DeliverAsync(
            Arg.Is<DeliveryMessage>(m =>
                m.NotificationId == seeded.NotificationId &&
                m.Title == "Hello" &&
                m.RecipientIds.Order().SequenceEqual(RecipientIds)),
            Arg.Is<DeliveryContext>(c => c.DeliveryId == seeded.Id && c.Attempt == 1),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetryLater_KeepsTheRowPending_AndSchedulesTheNextAttemptWithBackoff()
    {
        AnyDelivery().Returns(new DeliveryResult.RetryLater("timeout"));
        NotificationDelivery seeded = await SeedAsync();
        DateTimeOffset before = DateTimeOffset.UtcNow;

        await ProcessAsync();

        NotificationDelivery row = await ReloadAsync(seeded.Id);
        Assert.Equal(DeliveryStatus.Pending, row.Status);
        Assert.Null(row.ProcessedAt);
        Assert.Equal(1, row.Attempts);
        Assert.Equal("timeout", row.LastError);
        Assert.InRange(row.NextAttemptAt, before.AddSeconds(5), DateTimeOffset.UtcNow.AddSeconds(5));
    }

    [Fact]
    public async Task RetryLater_WithRetryAfter_SchedulesTheNextAttemptAfterThatDelay()
    {
        AnyDelivery().Returns(new DeliveryResult.RetryLater("rate limited", TimeSpan.FromMinutes(2)));
        NotificationDelivery seeded = await SeedAsync();
        DateTimeOffset before = DateTimeOffset.UtcNow;

        await ProcessAsync();

        NotificationDelivery row = await ReloadAsync(seeded.Id);
        Assert.InRange(row.NextAttemptAt, before.AddMinutes(2), DateTimeOffset.UtcNow.AddMinutes(2));
    }

    [Fact]
    public async Task RetryLater_OnTheLastAllowedAttempt_MarksTheRowFailed()
    {
        AnyDelivery().Returns(new DeliveryResult.RetryLater("timeout"));
        NotificationDelivery seeded = await SeedAsync(attempts: 2);

        await ProcessAsync();

        NotificationDelivery row = await ReloadAsync(seeded.Id);
        Assert.Equal(DeliveryStatus.Failed, row.Status);
        Assert.NotNull(row.ProcessedAt);
        Assert.Equal(3, row.Attempts);
        Assert.Equal("timeout", row.LastError);
    }

    [Fact]
    public async Task GiveUp_MarksTheRowFailed_WithoutRetrying()
    {
        AnyDelivery().Returns(new DeliveryResult.GiveUp("bad address"));
        NotificationDelivery seeded = await SeedAsync();

        await ProcessAsync();

        NotificationDelivery row = await ReloadAsync(seeded.Id);
        Assert.Equal(DeliveryStatus.Failed, row.Status);
        Assert.Equal(1, row.Attempts);
        Assert.Equal("bad address", row.LastError);
    }

    [Fact]
    public async Task ChannelException_IsTreatedAsRetryLater()
    {
        AnyDelivery().ThrowsAsync(new InvalidOperationException("SignalR is down."));
        NotificationDelivery seeded = await SeedAsync();

        await ProcessAsync();

        NotificationDelivery row = await ReloadAsync(seeded.Id);
        Assert.Equal(DeliveryStatus.Pending, row.Status);
        Assert.Equal(1, row.Attempts);
        Assert.Equal("SignalR is down.", row.LastError);
    }

    [Fact]
    public async Task ExpiredDelivery_IsMarkedExpired_WithoutCallingTheChannel()
    {
        NotificationDelivery seeded = await SeedAsync(expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));

        await ProcessAsync();

        NotificationDelivery row = await ReloadAsync(seeded.Id);
        Assert.Equal(DeliveryStatus.Expired, row.Status);
        Assert.NotNull(row.ProcessedAt);
        await _channel.DidNotReceive().DeliverAsync(
            Arg.Any<DeliveryMessage>(), Arg.Any<DeliveryContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeliveryNotDueYet_IsLeftUntouched()
    {
        NotificationDelivery seeded = await SeedAsync(nextAttemptAt: DateTimeOffset.UtcNow.AddMinutes(1));

        int processed = await ProcessAsync();

        NotificationDelivery row = await ReloadAsync(seeded.Id);
        Assert.Equal(0, processed);
        Assert.Equal(DeliveryStatus.Pending, row.Status);
        await _channel.DidNotReceive().DeliverAsync(
            Arg.Any<DeliveryMessage>(), Arg.Any<DeliveryContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownChannel_IsLeftPending_ForAnInstanceThatRegistersIt()
    {
        NotificationDelivery seeded = await SeedAsync(channel: "carrier-pigeon");

        int processed = await ProcessAsync();

        NotificationDelivery row = await ReloadAsync(seeded.Id);
        Assert.Equal(0, processed);
        Assert.Equal(DeliveryStatus.Pending, row.Status);
        Assert.Equal(0, row.Attempts);
        Assert.Equal(seeded.NextAttemptAt, row.NextAttemptAt, TimeSpan.FromMilliseconds(1)); // not leased
        await _channel.DidNotReceive().DeliverAsync(
            Arg.Any<DeliveryMessage>(), Arg.Any<DeliveryContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConcurrentProcessors_DeliverEachRowExactlyOnce()
    {
        const int rowCount = 20;
        ConcurrentBag<Guid> delivered = [];
        AnyDelivery().Returns(async Task<DeliveryResult> (CallInfo call) =>
        {
            await Task.Delay(10); // keep rows in flight so the two processors overlap
            delivered.Add(call.Arg<DeliveryContext>().DeliveryId);
            return new DeliveryResult.Delivered();
        });
        for (int i = 0; i < rowCount; i++)
        {
            await SeedAsync();
        }

        // Two workers, each with its own DbContext, draining in small batches at the same time.
        async Task DrainAsync()
        {
            while (await ProcessAsync(batchSize: 5) > 0)
            {
            }
        }
        await Task.WhenAll(DrainAsync(), DrainAsync());

        Assert.Equal(rowCount, delivered.Count);
        Assert.Equal(rowCount, delivered.Distinct().Count());
    }

    [Fact]
    public async Task ClaimedRow_IsLeased_SoAnotherProcessorSkipsItWhileItIsBeingDelivered()
    {
        int? processedByOther = null;
        AnyDelivery().Returns(async Task<DeliveryResult> (CallInfo _) =>
        {
            // The claim's statement has committed, so no row lock is held now: only the lease protects the row.
            processedByOther ??= await ProcessAsync();
            return new DeliveryResult.Delivered();
        });
        NotificationDelivery seeded = await SeedAsync();

        int processed = await ProcessAsync();

        Assert.Equal(1, processed);
        Assert.Equal(0, processedByOther);
        Assert.Equal(DeliveryStatus.Delivered, (await ReloadAsync(seeded.Id)).Status);
    }

    [Fact]
    public async Task SaveFailure_ForOneRow_DoesNotStopTheRestOfTheBatch()
    {
        Guid? deletedDeliveryId = null;
        AnyDelivery().Returns(async Task<DeliveryResult> (CallInfo call) =>
        {
            if (deletedDeliveryId is null)
            {
                // The notification is deleted while it is being delivered; the cascade removes the delivery row,
                // so saving this row's result updates 0 rows and EF throws DbUpdateConcurrencyException.
                deletedDeliveryId = call.Arg<DeliveryContext>().DeliveryId;
                Guid notificationId = call.Arg<DeliveryMessage>().NotificationId;
                await using AsyncServiceScope scope = Factory.Services.CreateAsyncScope();
                NotificationsDbContext db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
                await db.Notifications.Where(n => n.Id == notificationId).ExecuteDeleteAsync(TestContext.Current.CancellationToken);
            }

            return new DeliveryResult.Delivered();
        });
        NotificationDelivery first = await SeedAsync();
        NotificationDelivery second = await SeedAsync();

        int processed = await ProcessAsync();

        Guid survivorId = deletedDeliveryId == first.Id ? second.Id : first.Id;
        Assert.Equal(2, processed);
        Assert.Equal(DeliveryStatus.Delivered, (await ReloadAsync(survivorId)).Status);
    }

    /// <summary>A call to the fake channel matching any arguments, for setting up what it returns or throws.</summary>
    private Task<DeliveryResult> AnyDelivery() =>
        _channel.DeliverAsync(Arg.Any<DeliveryMessage>(), Arg.Any<DeliveryContext>(), Arg.Any<CancellationToken>());

    private static IDeliveryChannel CreateChannel()
    {
        IDeliveryChannel channel = Substitute.For<IDeliveryChannel>();
        channel.Name.Returns(ChannelName);
        channel.Policy.Returns(new DeliveryPolicy { MaxAttempts = 3 });
        return channel;
    }

    /// <summary>Runs one batch with a fresh DbContext, as the worker will.</summary>
    private async Task<int> ProcessAsync(int batchSize = BatchSize)
    {
        await using AsyncServiceScope scope = Factory.Services.CreateAsyncScope();
        NotificationsDbContext db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        DeliveryProcessor processor = new(db, [_channel], NullLogger<DeliveryProcessor>.Instance);
        return await processor.ProcessBatchAsync(batchSize, LeaseDuration, TestContext.Current.CancellationToken);
    }

    /// <summary>Stores a notification for user-1 and user-2 with one Pending delivery, due now unless told otherwise.</summary>
    private async Task<NotificationDelivery> SeedAsync(
        string channel = ChannelName,
        int attempts = 0,
        DateTimeOffset? nextAttemptAt = null,
        DateTimeOffset? expiresAt = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Notification notification = new()
        {
            Source = "test",
            EventId = $"evt-{Guid.NewGuid():N}",
            Type = "test-type",
            Title = "Hello",
            CreatedAt = now,
            Recipients = RecipientIds.Select(id => new UserNotification { RecipientId = id, CreatedAt = now }).ToList(),
        };
        NotificationDelivery delivery = new()
        {
            NotificationId = notification.Id,
            Channel = channel,
            CreatedAt = now,
            Attempts = attempts,
            NextAttemptAt = nextAttemptAt ?? now.AddSeconds(-1),
            ExpiresAt = expiresAt,
        };

        await using AsyncServiceScope scope = Factory.Services.CreateAsyncScope();
        NotificationsDbContext db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        db.Notifications.Add(notification);
        db.NotificationDeliveries.Add(delivery);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return delivery;
    }

    private async Task<NotificationDelivery> ReloadAsync(Guid deliveryId)
    {
        await using AsyncServiceScope scope = Factory.Services.CreateAsyncScope();
        NotificationsDbContext db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        return await db.NotificationDeliveries.SingleAsync(d => d.Id == deliveryId, TestContext.Current.CancellationToken);
    }
}
