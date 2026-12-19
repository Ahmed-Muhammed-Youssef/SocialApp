using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Notifications.API.Common;
using Notifications.API.Features.Inbox;
using Notifications.API.Features.Push;
using Notifications.API.Data;
using Notifications.API.Delivery.Channels;
using Notifications.API.Delivery.Channels.SignalR;
using Notifications.API.Delivery.Worker;
using Notifications.API.Data.Entities;
using Notifications.API.Test.Infrastructure;
using Testcontainers.PostgreSql;

namespace Notifications.API.Test.Delivery.Worker;

/// <summary>
/// Full end-to-end integration tests for the registered <see cref="DeliveryWorker"/> against real PostgreSQL.
/// Each test spins up its own isolated <see cref="WebApplicationFactory{TEntryPoint}"/> pointing at the class's
/// Postgres container so exactly one worker runs against the database per test.
/// </summary>
public sealed class DeliveryWorkerIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private readonly PostgreSqlContainer _pgContainer = new PostgreSqlBuilder("postgres:17-alpine")
        .WithName($"NotificationsWorkerDb-{Guid.NewGuid():N}")
        .Build();

    public async ValueTask InitializeAsync()
    {
        await _pgContainer.StartAsync();

        var options = new DbContextOptionsBuilder<NotificationsDbContext>();
        DependencyInjection.ConfigureDbContext(options, _pgContainer.GetConnectionString());
        await using var db = new NotificationsDbContext(options.Options);
        await db.Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _pgContainer.StopAsync();
        await _pgContainer.DisposeAsync();
    }

    [Fact]
    public async Task Push_WakesWorkerViaSignal_DeliversViaSignalR_AndMarksRowDelivered()
    {
        var spyHub = new CapturingHubContext();
        await using WorkerTestApp app = await CreateAppAsync(
            configureSettings: builder => builder.UseSetting("DeliveryWorker:PollInterval", "01:00:00"),
            configureServices: services => ReplaceHubContext(services, spyHub));

        string user1 = $"worker-u1-{Guid.NewGuid():N}";
        string user2 = $"worker-u2-{Guid.NewGuid():N}";
        PushNotificationRequest request = MakeRequest(recipientIds: [user1, user2]);

        HttpResponseMessage response = await app.Client.PostAsJsonAsync(
            Routes.Push, request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        NotificationDelivery delivered = await WaitForDeliveryAsync(
            app, request.Source, request.EventId, d => d.Status == DeliveryStatus.Delivered);

        Assert.NotNull(delivered.ProcessedAt);
        Assert.Equal(0, delivered.Attempts);
        Assert.Null(delivered.LastError);

        CapturedPush push = Assert.Single(spyHub.Pushes);
        Assert.Equal(request.Title, push.Notification.Title);
        Assert.Equal(request.Type, push.Notification.Type);
        Assert.Equal(request.Body, push.Notification.Body);
        Assert.Equal(new[] { user1, user2 }.Order(), push.RecipientIds.Order());
    }

    [Fact]
    public async Task Push_WhenSignalRFails_Returns201_AndWorkerSchedulesRetryWithBackoff()
    {
        await using WorkerTestApp app = await CreateAppAsync(
            configureSettings: builder => builder.UseSetting("DeliveryWorker:PollInterval", "01:00:00"),
            configureServices: services => ReplaceHubContext(services, new ThrowingHubContext()));

        PushNotificationRequest request = MakeRequest();

        HttpResponseMessage response = await app.Client.PostAsJsonAsync(
            Routes.Push, request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        NotificationDelivery retried = await WaitForDeliveryAsync(
            app, request.Source, request.EventId, d => d.Attempts == 1);

        Assert.Equal(DeliveryStatus.Pending, retried.Status);
        Assert.Null(retried.ProcessedAt);
        Assert.Equal("SignalR is down.", retried.LastError);
        Assert.True(retried.NextAttemptAt > retried.CreatedAt);
    }

    [Fact]
    public async Task Worker_MarksDeliveryFailed_WhenMaxAttemptsReached()
    {
        await using WorkerTestApp app = await CreateAppAsync(
            configureSettings: builder => builder.UseSetting("DeliveryWorker:PollInterval", "01:00:00"),
            configureServices: services => ReplaceHubContext(services, new ThrowingHubContext()));

        // SignalRDeliveryChannel has MaxAttempts = 3; seeding Attempts = 2 makes the next failure terminal.
        NotificationDelivery seeded = await SeedDeliveryAsync(app, attempts: 2);
        app.Services.GetRequiredService<DeliverySignal>().Notify();

        NotificationDelivery failed = await WaitForDeliveryByIdAsync(
            app, seeded.Id, d => d.Status == DeliveryStatus.Failed);

        Assert.NotNull(failed.ProcessedAt);
        Assert.Equal(3, failed.Attempts);
        Assert.Equal("SignalR is down.", failed.LastError);
    }

    [Fact]
    public async Task Worker_MarksExpiredDelivery_WithoutCallingSignalR()
    {
        var spyHub = new CapturingHubContext();
        await using WorkerTestApp app = await CreateAppAsync(
            configureSettings: builder => builder.UseSetting("DeliveryWorker:PollInterval", "01:00:00"),
            configureServices: services => ReplaceHubContext(services, spyHub));

        NotificationDelivery seeded = await SeedDeliveryAsync(app, expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        app.Services.GetRequiredService<DeliverySignal>().Notify();

        NotificationDelivery expired = await WaitForDeliveryByIdAsync(
            app, seeded.Id, d => d.Status == DeliveryStatus.Expired);

        Assert.NotNull(expired.ProcessedAt);
        Assert.Equal(0, expired.Attempts);
        Assert.Empty(spyHub.Pushes);
    }

    [Fact]
    public async Task Worker_DrainsMultipleBatchesImmediately_WhenBacklogExceedsBatchSize()
    {
        const int totalNotifications = 8;
        var spyHub = new CapturingHubContext();
        await using WorkerTestApp app = await CreateAppAsync(
            configureSettings: builder =>
            {
                builder.UseSetting("DeliveryWorker:BatchSize", "3");
                builder.UseSetting("DeliveryWorker:PollInterval", "01:00:00");
            },
            configureServices: services => ReplaceHubContext(services, spyHub));

        // Seed 8 due deliveries directly so the entire backlog exists before a single wake-up.
        List<Guid> seededIds = [];
        for (int i = 0; i < totalNotifications; i++)
        {
            NotificationDelivery seeded = await SeedDeliveryAsync(app);
            seededIds.Add(seeded.Id);
        }

        app.Services.GetRequiredService<DeliverySignal>().Notify();

        await WaitUntilAsync(async () =>
        {
            await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
            NotificationsDbContext db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            int deliveredCount = await db.NotificationDeliveries
                .CountAsync(d => seededIds.Contains(d.Id) && d.Status == DeliveryStatus.Delivered, TestContext.Current.CancellationToken);
            return deliveredCount == totalNotifications;
        });

        Assert.Equal(totalNotifications, spyHub.Pushes.Count);
    }

    [Fact]
    public async Task Worker_DeliversViaPollInterval_WhenNoSignalIsSent()
    {
        var spyHub = new CapturingHubContext();
        await using WorkerTestApp app = await CreateAppAsync(
            configureSettings: builder => builder.UseSetting("DeliveryWorker:PollInterval", "00:00:00.100"),
            configureServices: services => ReplaceHubContext(services, spyHub));

        // Insert straight into Postgres without calling DeliverySignal.Notify() (simulates another instance writing).
        NotificationDelivery seeded = await SeedDeliveryAsync(app);

        NotificationDelivery delivered = await WaitForDeliveryByIdAsync(
            app, seeded.Id, d => d.Status == DeliveryStatus.Delivered);

        Assert.NotNull(delivered.ProcessedAt);
        Assert.Single(spyHub.Pushes);
    }

    [Fact]
    public void Worker_RejectsInvalidOptionsOnStartup()
    {
        using var factory = new WorkerTestFactory(
            _pgContainer.GetConnectionString(),
            configureSettings: builder => builder.UseSetting("DeliveryWorker:BatchSize", "0"));

        Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
    }

    // ──────────────────────────────────────────────────────────────
    //  Helpers
    // ──────────────────────────────────────────────────────────────

    private async Task<WorkerTestApp> CreateAppAsync(
        Action<IWebHostBuilder>? configureSettings = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var options = new DbContextOptionsBuilder<NotificationsDbContext>();
        DependencyInjection.ConfigureDbContext(options, _pgContainer.GetConnectionString());
        await using (var db = new NotificationsDbContext(options.Options))
        {
            await db.Notifications.ExecuteDeleteAsync(TestContext.Current.CancellationToken);
        }

        return new WorkerTestApp(_pgContainer.GetConnectionString(), configureSettings, configureServices);
    }

    private static void ReplaceHubContext(IServiceCollection services, IHubContext<NotificationsHub, INotificationsClient> hubContext)
    {
        services.RemoveAll<IHubContext<NotificationsHub, INotificationsClient>>();
        services.AddSingleton(hubContext);
    }

    private static async Task<NotificationDelivery> SeedDeliveryAsync(
        WorkerTestApp app,
        int attempts = 0,
        DateTimeOffset? expiresAt = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Notification notification = new()
        {
            Source = "worker-test",
            EventId = $"evt-{Guid.NewGuid():N}",
            Type = "test-type",
            Title = "Seeded notification",
            CreatedAt = now,
            Recipients = [new UserNotification { RecipientId = $"user-{Guid.NewGuid():N}", CreatedAt = now }],
        };
        NotificationDelivery delivery = new()
        {
            NotificationId = notification.Id,
            Channel = SignalRDeliveryChannel.ChannelName,
            CreatedAt = now,
            Attempts = attempts,
            NextAttemptAt = now.AddSeconds(-1),
            ExpiresAt = expiresAt,
        };

        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        NotificationsDbContext db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        db.Notifications.Add(notification);
        db.NotificationDeliveries.Add(delivery);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return delivery;
    }

    private static async Task<NotificationDelivery> WaitForDeliveryAsync(
        WorkerTestApp app,
        string source,
        string eventId,
        Func<NotificationDelivery, bool> predicate)
    {
        NotificationDelivery? match = null;
        await WaitUntilAsync(async () =>
        {
            await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
            NotificationsDbContext db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            NotificationDelivery? row = await db.NotificationDeliveries
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    d => d.Notification!.Source == source && d.Notification.EventId == eventId,
                    TestContext.Current.CancellationToken);

            if (row is not null && predicate(row))
            {
                match = row;
                return true;
            }

            return false;
        });

        return match!;
    }

    private static async Task<NotificationDelivery> WaitForDeliveryByIdAsync(
        WorkerTestApp app,
        Guid deliveryId,
        Func<NotificationDelivery, bool> predicate)
    {
        NotificationDelivery? match = null;
        await WaitUntilAsync(async () =>
        {
            await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
            NotificationsDbContext db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            NotificationDelivery? row = await db.NotificationDeliveries
                .AsNoTracking()
                .SingleOrDefaultAsync(d => d.Id == deliveryId, TestContext.Current.CancellationToken);

            if (row is not null && predicate(row))
            {
                match = row;
                return true;
            }

            return false;
        });

        return match!;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + WaitTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), TestContext.Current.CancellationToken);
        }

        Assert.Fail($"Condition was not met within {WaitTimeout}.");
    }

    private static PushNotificationRequest MakeRequest(List<string>? recipientIds = null) => new()
    {
        Source = "worker-test",
        EventId = $"evt-{Guid.NewGuid():N}",
        Type = "direct-message",
        Title = "New message",
        Body = "Hello from worker integration test",
        RecipientIds = recipientIds ?? [$"user-{Guid.NewGuid():N}"],
    };

    private sealed class WorkerTestApp : IAsyncDisposable
    {
        private readonly WorkerTestFactory _factory;

        public WorkerTestApp(
            string connectionString,
            Action<IWebHostBuilder>? configureSettings = null,
            Action<IServiceCollection>? configureServices = null)
        {
            _factory = new WorkerTestFactory(connectionString, configureSettings, configureServices);
            Client = _factory.CreateClient();
            Client.DefaultRequestHeaders.Add(InternalApiKeyOptions.HeaderName, NotificationsWebAppFactory.TestInternalApiKey);
        }

        public HttpClient Client { get; }
        public IServiceProvider Services => _factory.Services;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _factory.DisposeAsync();
        }
    }

    private sealed class WorkerTestFactory(
        string connectionString,
        Action<IWebHostBuilder>? configureSettings = null,
        Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:NotificationsConnection", connectionString);
            builder.UseSetting("Jwt:Key", NotificationsWebAppFactory.TestSigningKey);
            builder.UseSetting("Jwt:Issuer", NotificationsWebAppFactory.TestIssuer);
            builder.UseSetting("Jwt:Audience", NotificationsWebAppFactory.TestAudience);
            builder.UseSetting("InternalAuth:ApiKey", NotificationsWebAppFactory.TestInternalApiKey);
            builder.UseEnvironment("Development");

            configureSettings?.Invoke(builder);

            if (configureServices is not null)
            {
                builder.ConfigureTestServices(configureServices);
            }
        }
    }

    private sealed record CapturedPush(IReadOnlyList<string> RecipientIds, NotificationResponse Notification);

    private sealed class CapturingHubContext : IHubContext<NotificationsHub, INotificationsClient>
    {
        private readonly ConcurrentQueue<CapturedPush> _pushes = new();

        public ConcurrentQueue<CapturedPush> Pushes => _pushes;

        public IHubClients<INotificationsClient> Clients { get; }

        public IGroupManager Groups => throw new NotSupportedException();

        public CapturingHubContext()
        {
            Clients = new CapturingHubClients(_pushes);
        }

        private sealed class CapturingHubClients(ConcurrentQueue<CapturedPush> pushes) : IHubClients<INotificationsClient>
        {
            public INotificationsClient All => throw new NotSupportedException();
            public INotificationsClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
            INotificationsClient IHubClients<INotificationsClient>.Client(string connectionId) => throw new NotSupportedException();
            public INotificationsClient Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
            public INotificationsClient Group(string groupName) => throw new NotSupportedException();
            public INotificationsClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
            public INotificationsClient Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
            public INotificationsClient User(string userId) => new CapturingClient([userId], pushes);
            public INotificationsClient Users(IReadOnlyList<string> userIds) => new CapturingClient(userIds, pushes);
        }

        private sealed class CapturingClient(IReadOnlyList<string> recipientIds, ConcurrentQueue<CapturedPush> pushes)
            : INotificationsClient
        {
            public Task ReceiveNotification(NotificationResponse notification)
            {
                pushes.Enqueue(new CapturedPush(recipientIds, notification));
                return Task.CompletedTask;
            }
        }
    }
}
