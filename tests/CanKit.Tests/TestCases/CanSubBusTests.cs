using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Adapter.CANsub;
using CanKit.Adapter.CANsub.Protocol;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

/// <summary>
/// CANsub bus behaviour that does not need a device: the bus runs over a fake connection.
/// </summary>
public class CanSubBusTests
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(10);

    private static CanSubBus OpenBus(FakeConnection connection, TimeSpan closeTimeout,
        ChannelWorkMode workMode = ChannelWorkMode.Normal)
    {
        var options = new CanSubBusOptions(new CanSubProvider())
        {
            Address = "cansub.test",
            ChannelIndex = 1,
            WorkMode = workMode
        };
        return new CanSubBus(options, new CanSubTransceiver(), (_, _, _) => connection, closeTimeout);
    }

    private static async Task Within(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(_limit, TestContext.Current.CancellationToken));
        finished.Should().BeSameAs(task, "the call must not hang");
        await task;
    }

    private static CanFrame[] Frames(int count) =>
        Enumerable.Range(0, count).Select(i => CanFrame.Classic(i & 0x7FF, new byte[] { 1, 2, 3, 4 })).ToArray();

    [Fact]
    public async Task Dispose_Returns_In_Bounded_Time_When_The_Sender_Is_Stalled()
    {
        var connection = new FakeConnection { StallSend = true };
        var bus = OpenBus(connection, TimeSpan.FromMilliseconds(100));
        try
        {
            bus.Send(Frames(1), 0).Should().Be(1);
            connection.SendStarted.Wait(_limit, TestContext.Current.CancellationToken).Should().BeTrue();

            var dispose = Task.Run(bus.Dispose, TestContext.Current.CancellationToken);

            await Within(dispose);
            connection.AbortQueuedCalls.Should().Be(1);
            connection.AbortCalls.Should().Be(1);
            connection.DisposeCalls.Should().Be(1);
        }
        finally
        {
            connection.ReleaseSend();
        }
    }

    [Fact]
    public void Send_Returns_The_Queued_Count_When_The_Queue_Stays_Full()
    {
        var connection = new FakeConnection { StallSend = true };
        var bus = OpenBus(connection, TimeSpan.FromMilliseconds(100));
        try
        {
            // The sender takes this frame and stalls, so the queue is empty and nothing drains it any more.
            bus.Send(Frames(1), 0).Should().Be(1);
            connection.SendStarted.Wait(_limit, TestContext.Current.CancellationToken).Should().BeTrue();

            bus.Send(Frames(CanSubBus.SendQueueCapacity + 500), 0).Should().Be(CanSubBus.SendQueueCapacity);
            bus.Send(Frames(1), 0).Should().Be(0, "a full queue accepts nothing without a timeout");

            var started = Environment.TickCount;
            bus.Send(Frames(10), 100).Should().Be(0);
            unchecked(Environment.TickCount - started).Should().BeGreaterThanOrEqualTo(80)
                .And.BeLessThan(5000, "the wait for queue space ends at the timeout");
        }
        finally
        {
            bus.Dispose();
            connection.ReleaseSend();
        }
    }

    [Fact]
    public void Send_Is_Rejected_In_Listen_Only_Mode()
    {
        var connection = new FakeConnection();
        var bus = OpenBus(connection, TimeSpan.FromMilliseconds(100), ChannelWorkMode.ListenOnly);
        try
        {
            var send = () => bus.Send(Frames(1), 0);
            send.Should().Throw<InvalidOperationException>();
            connection.SendCalls.Should().Be(0);
        }
        finally
        {
            bus.Dispose();
        }
    }

    [Fact]
    public async Task Concurrent_Dispose_Runs_The_Close_Sequence_Once()
    {
        var connection = new FakeConnection { BlockClose = true };
        var bus = OpenBus(connection, _limit);

        var first = Task.Run(bus.Dispose, TestContext.Current.CancellationToken);
        connection.CloseEntered.Wait(_limit, TestContext.Current.CancellationToken).Should().BeTrue();

        // The first call is inside the close sequence: a second call returns at once and does not repeat it.
        var second = Task.Run(bus.Dispose, TestContext.Current.CancellationToken);
        await Within(second);
        first.IsCompleted.Should().BeFalse();

        connection.ReleaseClose();
        await Within(first);
        connection.CloseCalls.Should().Be(1);
        connection.DisposeCalls.Should().Be(1);
    }

    /// <summary>A connection that never talks to a device. Receive stays pending until the close or an abort.</summary>
    private sealed class FakeConnection : ICanSubConnection
    {
        private readonly TaskCompletionSource<WebSocketReceiveResult> _receive =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _send = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _close = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sendCalls, _closeCalls, _abortQueuedCalls, _abortCalls, _disposeCalls;

        public bool StallSend { get; set; }
        public bool BlockClose { get; set; }
        public ManualResetEventSlim SendStarted { get; } = new();
        public ManualResetEventSlim CloseEntered { get; } = new();
        public int SendCalls => Volatile.Read(ref _sendCalls);
        public int CloseCalls => Volatile.Read(ref _closeCalls);
        public int AbortQueuedCalls => Volatile.Read(ref _abortQueuedCalls);
        public int AbortCalls => Volatile.Read(ref _abortCalls);
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);

        public void ReleaseSend() => _send.TrySetResult(true);
        public void ReleaseClose() => _close.TrySetResult(true);

        public void Open(string phyJson, IReadOnlyList<string> filtersJson)
        {
        }

        public string Get(string path) => "{}";

        public Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer) => _receive.Task;

        public Task SendAsync(byte[] data, CancellationToken token)
        {
            Interlocked.Increment(ref _sendCalls);
            SendStarted.Set();
            return StallSend ? _send.Task : Task.CompletedTask;
        }

        public async Task CloseOutputAsync()
        {
            Interlocked.Increment(ref _closeCalls);
            CloseEntered.Set();
            if (BlockClose) await _close.Task.ConfigureAwait(false);
            _receive.TrySetResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
        }

        public void AbortQueued() => Interlocked.Increment(ref _abortQueuedCalls);

        public void Abort()
        {
            Interlocked.Increment(ref _abortCalls);
            _receive.TrySetException(new WebSocketException("aborted"));
        }

        public void Dispose() => Interlocked.Increment(ref _disposeCalls);
    }
}
