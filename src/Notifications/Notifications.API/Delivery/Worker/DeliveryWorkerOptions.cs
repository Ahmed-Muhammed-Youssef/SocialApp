namespace Notifications.API.Delivery.Worker;

/// <summary>Settings for <see cref="DeliveryWorker"/>, bound from the <see cref="SectionName"/> configuration section.</summary>
public sealed class DeliveryWorkerOptions
{
    public const string SectionName = "DeliveryWorker";
    /// <summary>The most deliveries claimed per batch. A full batch is followed by another one straight away.</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>How long to wait after a batch that was not full (the queue is drained).</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long claimed rows stay hidden from other workers. Must be longer than the slowest full batch,
    /// or a row can be claimed again while it is still being delivered.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long to wait after a batch failed (e.g. the database is down).</summary>
    public TimeSpan ErrorDelay { get; set; } = TimeSpan.FromSeconds(10);
}
