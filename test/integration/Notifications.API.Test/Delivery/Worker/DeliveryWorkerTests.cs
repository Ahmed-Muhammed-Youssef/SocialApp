using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Notifications.API.Delivery.Channels;
using Notifications.API.Delivery.Channels.SignalR;
using Notifications.API.Delivery.Worker;

namespace Notifications.API.Test.Delivery.Worker;

/// <summary>
/// Tests for the <see cref="DeliveryWorker"/> loop with a fake processor; no Docker.
/// Instead of a fake clock, "did it wait?" is tested with an hour-long interval: a call that arrives anyway didn't wait.
/// </summary>
public sealed class DeliveryWorkerTests : IDisposable
{
    private const int BatchSize = 10;
    private static readonly TimeSpan Forever = TimeSpan.FromHours(1);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

    private readonly DeliverySignal _defaultSignal = new();
    private int _scopes;

    public void Dispose() => _defaultSignal.Dispose();

    [Fact]
    public async Task FullBatch_IsFollowedImmediatelyByAnotherBatch()
    {
        var processor = new FakeProcessor(call => call == 1 ? BatchSize : 0);
        using DeliveryWorker worker = await StartAsync(processor);

        Assert.True(await processor.WaitForCallAsync(CallTimeout));
        Assert.True(await processor.WaitForCallAsync(CallTimeout), "A full batch should not wait for the poll interval.");

        await StopAsync(worker);
    }

    [Fact]
    public async Task PartialBatch_WaitsForThePollInterval()
    {
        var processor = new FakeProcessor(_ => BatchSize - 1);
        using DeliveryWorker worker = await StartAsync(processor);

        Assert.True(await processor.WaitForCallAsync(CallTimeout));
        Assert.False(await processor.WaitForCallAsync(TimeSpan.FromMilliseconds(300)), "A partial batch should wait.");
        Assert.Equal(1, processor.Calls);

        await StopAsync(worker);
    }

    [Fact]
    public async Task FailedBatch_IsRetriedAfterTheErrorDelay()
    {
        var processor = new FakeProcessor(call => call == 1 ? throw new InvalidOperationException("database is down") : 0);
        using DeliveryWorker worker = await StartAsync(processor, errorDelay: TimeSpan.FromMilliseconds(10));

        Assert.True(await processor.WaitForCallAsync(CallTimeout));
        Assert.True(await processor.WaitForCallAsync(CallTimeout), "The loop should survive a failed batch.");

        await StopAsync(worker);
    }

    [Fact]
    public async Task Stop_WhileWaiting_EndsTheWaitPromptly()
    {
        var processor = new FakeProcessor(_ => 0);
        using DeliveryWorker worker = await StartAsync(processor);
        Assert.True(await processor.WaitForCallAsync(CallTimeout)); // now waiting for an hour

        var stopwatch = Stopwatch.StartNew();
        await StopAsync(worker);

        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.True(stopwatch.Elapsed < CallTimeout, $"Stopping took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task EachBatch_UsesANewScope()
    {
        var processor = new FakeProcessor(call => call <= 3 ? BatchSize : 0);
        using DeliveryWorker worker = await StartAsync(processor);

        for (int i = 0; i < 4; i++)
        {
            Assert.True(await processor.WaitForCallAsync(CallTimeout));
        }

        await StopAsync(worker);
        Assert.Equal(4, _scopes);
    }

    [Fact]
    public async Task Signal_WakesTheWorkerBeforeThePollInterval()
    {
        using var signal = new DeliverySignal();
        var processor = new FakeProcessor(_ => 0);
        using DeliveryWorker worker = await StartAsync(processor, signal: signal);

        Assert.True(await processor.WaitForCallAsync(CallTimeout)); // now waiting PollInterval (1 hour)
        signal.Notify();

        Assert.True(await processor.WaitForCallAsync(CallTimeout), "Notify should wake the worker early.");

        await StopAsync(worker);
    }

    [Fact]
    public async Task Signal_DoesNotShortenTheErrorDelay()
    {
        using var signal = new DeliverySignal();
        var processor = new FakeProcessor(call => call == 1 ? throw new InvalidOperationException("database is down") : 0);
        using DeliveryWorker worker = await StartAsync(processor, signal: signal);

        Assert.True(await processor.WaitForCallAsync(CallTimeout)); // now waiting ErrorDelay (1 hour)
        signal.Notify();

        Assert.False(await processor.WaitForCallAsync(TimeSpan.FromMilliseconds(300)), "Notify must not shorten ErrorDelay.");
        Assert.Equal(1, processor.Calls);

        await StopAsync(worker);
    }

    private async Task<DeliveryWorker> StartAsync(FakeProcessor processor, TimeSpan? errorDelay = null, DeliverySignal? signal = null)
    {
        var services = new ServiceCollection();
        // Scoped factory: it runs once per scope, so counting its calls counts the scopes.
        services.AddScoped<IDeliveryProcessor>(_ =>
        {
            Interlocked.Increment(ref _scopes);
            return processor;
        });

        var options = Options.Create(new DeliveryWorkerOptions
        {
            BatchSize = BatchSize,
            PollInterval = Forever,
            ErrorDelay = errorDelay ?? Forever,
        });

        var worker = new DeliveryWorker(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            signal ?? _defaultSignal,
            options,
            NullLogger<DeliveryWorker>.Instance);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        return worker;
    }

    /// <summary>Stops the worker, failing (instead of hanging) if it doesn't stop within <see cref="CallTimeout"/>.</summary>
    private static async Task StopAsync(DeliveryWorker worker)
    {
        using var timeout = new CancellationTokenSource(CallTimeout);
        await worker.StopAsync(timeout.Token);
        Assert.True(worker.ExecuteTask!.IsCompleted, "The worker did not stop.");
    }

    /// <summary>Returns <c>onCall(callNumber)</c> (1-based) and lets the test wait for each call.</summary>
    private sealed class FakeProcessor(Func<int, int> onCall) : IDeliveryProcessor
    {
        private readonly Channel<int> _calls = Channel.CreateUnbounded<int>();
        private int _count;

        public int Calls => Volatile.Read(ref _count);

        public Task<int> ProcessBatchAsync(int batchSize, TimeSpan leaseDuration, CancellationToken ct)
        {
            int call = Interlocked.Increment(ref _count);
            _calls.Writer.TryWrite(call);
            return Task.FromResult(onCall(call)); // onCall may throw, like a failing batch
        }

        public async Task<bool> WaitForCallAsync(TimeSpan timeout)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                await _calls.Reader.ReadAsync(cts.Token);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }
}
