using System.Diagnostics;
using Notifications.API.Delivery.Channels;
using Notifications.API.Delivery.Channels.SignalR;
using Notifications.API.Delivery.Worker;

namespace Notifications.API.Test.Delivery.Worker;

/// <summary>Unit tests for <see cref="DeliverySignal"/>; pure in-memory, no Docker.</summary>
public sealed class DeliverySignalTests
{
    private static readonly TimeSpan Forever = TimeSpan.FromHours(1);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task NotifyBeforeWait_IsNotLost()
    {
        using var signal = new DeliverySignal();
        signal.Notify();

        bool woken = await signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);

        Assert.True(woken);
    }

    [Fact]
    public async Task NotifyWhileWaiting_ReturnsTrueEarly()
    {
        using var signal = new DeliverySignal();
        var stopwatch = Stopwatch.StartNew();

        Task<bool> waitTask = signal.WaitAsync(Forever, TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken);
        signal.Notify();

        bool woken = await waitTask;

        Assert.True(woken);
        Assert.True(stopwatch.Elapsed < WaitTimeout, $"Wait took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task Wait_ReturnsFalseAfterTimeout()
    {
        using var signal = new DeliverySignal();

        bool woken = await signal.WaitAsync(TimeSpan.FromMilliseconds(30), TestContext.Current.CancellationToken);

        Assert.False(woken);
    }

    [Fact]
    public async Task MultipleNotifies_MergeIntoOneWakeUp()
    {
        using var signal = new DeliverySignal();
        signal.Notify();
        signal.Notify();
        signal.Notify();

        Assert.True(await signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
        Assert.False(await signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cancellation_ReturnsFalseWithoutThrowing()
    {
        using var signal = new DeliverySignal();
        using var cts = new CancellationTokenSource();

        Task<bool> waitTask = signal.WaitAsync(Forever, cts.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken);
        await cts.CancelAsync();

        bool woken = await waitTask;

        Assert.False(woken);
    }
}
