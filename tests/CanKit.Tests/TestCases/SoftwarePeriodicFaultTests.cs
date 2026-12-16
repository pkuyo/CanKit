using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core.Utils;
using Xunit;

namespace CanKit.Tests.TestCases;

public class SoftwarePeriodicFaultTests
{
    // Use the coarse wait path on all platforms; there is no hardware or timing assertion.
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fault_is_reported_without_consuming_the_repeat_or_stopping_the_worker(bool fireImmediately)
    {
        var failure = new InvalidOperationException("Transmit failed.");
        using var bus = new StubBus(attempt => attempt switch { 1 => throw failure, 2 => 0, _ => 1 });
        using var tx = SoftwarePeriodicTx.Start(bus, CanFrame.Classic(0x123),
            new PeriodicTxOptions(Period, repeat: 0, fireImmediately: fireImmediately));
        int notifications = 0;
        object? actualSender = null;
        Exception? actualFailure = null;
        int remainingOnFault = 0;
        bool completed = false;

        tx.Faulted += (_, _) => throw new InvalidOperationException("Subscriber failed.");
        tx.Faulted += (sender, ex) =>
        {
            notifications++;
            actualSender = sender;
            actualFailure = ex;
            remainingOnFault = tx.RemainingCount;
        };
        tx.Completed += (_, _) => completed = true;
        tx.Update(repeatCount: 1);

        await WaitForWorkerAsync(tx);

        Assert.Same(tx, actualSender);
        Assert.Same(failure, actualFailure);
        Assert.Equal(1, notifications);
        Assert.Equal(1, remainingOnFault);
        Assert.Equal(3, bus.Attempts);
        Assert.Equal(0, tx.RemainingCount);
        Assert.True(completed);
        Assert.False(((SoftwarePeriodicTx)tx).IsRunning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fault_handler_can_update_and_stop_without_holding_the_transmit_gate(bool fireImmediately)
    {
        using var bus = new StubBus(_ => throw new InvalidOperationException("Transmit failed."));
        using var tx = SoftwarePeriodicTx.Start(bus, CanFrame.Classic(0x123),
            new PeriodicTxOptions(Period, repeat: 0, fireImmediately: fireImmediately));
        Task? update = null;
        bool updatedInsideHandler = false;
        bool completed = false;
        tx.Faulted += (_, _) =>
        {
            // Monitor locks are reentrant, so an update on the worker alone would not prove
            // that the callback runs outside the transmit lock.
            update = Task.Run(() => tx.Update(frame: CanFrame.Classic(0x456)));
            updatedInsideHandler = update.Wait(TimeSpan.FromSeconds(2));
            tx.Update(period: Period);
            tx.Stop();
        };
        tx.Completed += (_, _) => completed = true;
        tx.Update(repeatCount: 1);

        await WaitForWorkerAsync(tx);
        Assert.NotNull(update);
        await update;
        Assert.True(updatedInsideHandler);
        Assert.Equal(1, bus.Attempts);
        Assert.Equal(1, tx.RemainingCount);
        Assert.False(completed);
        Assert.False(((SoftwarePeriodicTx)tx).IsRunning);
    }

    private static async Task WaitForWorkerAsync(IPeriodicTx tx)
    {
        var worker = ((SoftwarePeriodicTx)tx).WorkerTask;
        Assert.NotNull(worker);
        Assert.Same(worker, await Task.WhenAny(worker, Task.Delay(Timeout)));
        await worker;
    }

    private sealed class StubBus(Func<int, int> send) : ICanBus
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);

        public int Transmit(CanFrame[] frames, int timeOut = 0) => send(Interlocked.Increment(ref _attempts));
        public int Transmit(IEnumerable<CanFrame> frames, int timeOut = 0) => throw new NotSupportedException();
        public int Transmit(ReadOnlySpan<CanFrame> frames, int timeOut = 0) => throw new NotSupportedException();
        public int Transmit(ArraySegment<CanFrame> frames, int timeOut = 0) => throw new NotSupportedException();
        public int Transmit(in CanFrame frame) => throw new NotSupportedException();
        public Task<int> TransmitAsync(IEnumerable<CanFrame> frames, int timeOut = 0,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> TransmitAsync(CanFrame frame, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IPeriodicTx TransmitPeriodic(CanFrame frame, PeriodicTxOptions options)
            => throw new NotSupportedException();

        public IBusRTOptionsConfigurator Options => throw new NotSupportedException();
        public BusState BusState => BusState.None;
        public BusNativeHandle NativeHandle => default;
        public void Reset() => throw new NotSupportedException();
        public void ClearBuffer() => throw new NotSupportedException();
        public float BusUsage() => throw new NotSupportedException();
        public CanErrorCounters ErrorCounters() => throw new NotSupportedException();
        public IEnumerable<CanReceiveData> Receive(int count = 1, int timeOut = 0)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<CanReceiveData>> ReceiveAsync(int count = 1, int timeOut = 0,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<CanReceiveData> GetFramesAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public void Dispose() { }

#pragma warning disable CS0067 // Required by ICanBus but not used by the stub.
        public event EventHandler<CanReceiveData>? FrameReceived;
        public event EventHandler<CanReceiveDataView>? FrameObserved;
        public event EventHandler<ICanErrorInfo>? ErrorFrameReceived;
        public event EventHandler<Exception>? BackgroundExceptionOccurred;
        public event EventHandler<Exception>? FaultOccurred;
#pragma warning restore CS0067
    }
}
