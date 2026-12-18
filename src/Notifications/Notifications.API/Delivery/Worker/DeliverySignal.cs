namespace Notifications.API.Delivery.Worker;

/// <summary>
/// In-process wake-up signal between the push endpoint and <see cref="DeliveryWorker"/>.
/// Holds at most one pending wake-up so notifications saved during a batch aren't lost,
/// while bursts collapse into a single wake-up.
/// </summary>
public sealed class DeliverySignal : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(0, 1);

    /// <summary>Records a pending wake-up. Never blocks and never throws.</summary>
    public void Notify()
    {
        if (_semaphore.CurrentCount == 0)
        {
            try
            {
                _semaphore.Release();
            }
            catch (SemaphoreFullException)
            {
                // Two threads raced on CurrentCount == 0; a wake-up is already queued.
            }
        }
    }

    /// <summary>
    /// Waits until <see cref="Notify"/> is called, <paramref name="timeout"/> elapses, or <paramref name="ct"/> is canceled.
    /// Returns <see langword="true"/> if woken by a notification; <see langword="false"/> on timeout or cancellation. Never throws.
    /// </summary>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await _semaphore.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public void Dispose() => _semaphore.Dispose();
}
