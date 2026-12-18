namespace Notifications.API.Delivery.Worker;

/// <summary>Processes one batch of due deliveries. The seam between <see cref="DeliveryWorker"/> and the outbox.</summary>
public interface IDeliveryProcessor
{
    /// <summary>
    /// Claims up to <paramref name="batchSize"/> due deliveries for <paramref name="leaseDuration"/>, processes them,
    /// and returns how many it claimed.
    /// </summary>
    Task<int> ProcessBatchAsync(int batchSize, TimeSpan leaseDuration, CancellationToken ct);
}
