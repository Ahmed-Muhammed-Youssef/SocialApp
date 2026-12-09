using Microsoft.Extensions.Options;

namespace Notifications.API.Delivery;

/// <summary>
/// Runs <see cref="IDeliveryProcessor"/> in a loop: straight again after a full batch, otherwise after
/// <see cref="DeliveryWorkerOptions.PollInterval"/>, or <see cref="DeliveryWorkerOptions.ErrorDelay"/> after a failure.
/// </summary>
public sealed class DeliveryWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<DeliveryWorkerOptions> options,
    ILogger<DeliveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DeliveryWorkerOptions settings = options.Value;

        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                int claimed = await ProcessBatchAsync(settings, stoppingToken);
                delay = claimed >= settings.BatchSize ? TimeSpan.Zero : settings.PollInterval;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return; // shutting down
            }
            catch (Exception ex)
            {
                // Never let the loop die: claimed rows come back when their lease ends.
                logger.LogError(ex, "Delivery batch failed; retrying in {ErrorDelay}", settings.ErrorDelay);
                delay = settings.ErrorDelay;
            }

            if (delay > TimeSpan.Zero)
            {
                // Shutdown ends the wait early without throwing; the loop condition then exits.
                await Task.Delay(delay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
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
