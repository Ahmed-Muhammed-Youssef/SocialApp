using Microsoft.Extensions.Options;

namespace Notifications.API.Delivery.Worker;

/// <summary>
/// Runs <see cref="IDeliveryProcessor"/> in a loop: straight again after a full batch, otherwise waits up to
/// <see cref="DeliveryWorkerOptions.PollInterval"/> (waking early when <see cref="DeliverySignal.Notify"/> is called),
/// or <see cref="DeliveryWorkerOptions.ErrorDelay"/> after a failure.
/// </summary>
public sealed class DeliveryWorker(
    IServiceScopeFactory scopeFactory,
    DeliverySignal signal,
    IOptions<DeliveryWorkerOptions> options,
    ILogger<DeliveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DeliveryWorkerOptions settings = options.Value;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                int claimed = await ProcessBatchAsync(settings, stoppingToken);
                if (claimed < settings.BatchSize)
                {
                    await signal.WaitAsync(settings.PollInterval, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return; // shutting down
            }
            catch (Exception ex)
            {
                // Never let the loop die: claimed rows come back when their lease ends.
                // Error back-off is not shortened by incoming notifications (e.g. during a DB outage).
                logger.LogError(ex, "Delivery batch failed; retrying in {ErrorDelay}", settings.ErrorDelay);
                await Task.Delay(settings.ErrorDelay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>
    /// One scope per batch: the worker is a singleton, but the DbContext and channels are scoped,
    /// and a fresh scope keeps EF's change tracker from growing for the app's lifetime.
    /// </summary>
    private async Task<int> ProcessBatchAsync(DeliveryWorkerOptions settings, CancellationToken ct)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IDeliveryProcessor processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessor>();
        return await processor.ProcessBatchAsync(settings.BatchSize, settings.LeaseDuration, ct);
    }
}
