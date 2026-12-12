#if FAKE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Adapter.ZLG;
using CanKit.Core;
using CanKit.Core.Diagnostics;
using CanKit.Tests.Utils;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

/// <summary>
/// Disposing a ZLG bus stops its poll loop. That is a normal shutdown: it must not throw and
/// must not be reported as a fault, however the dispose and the poll loop interleave.
/// </summary>
public class ZlgDisposeTests
{
    [Theory]
    [InlineData("zlg://ZCAN_PCIE_CANFD_200U?index=0#ch0", "zlg://ZCAN_PCIE_CANFD_200U?index=0#ch1")]
    [InlineData("zlg://ZCAN_USBCANFD_200U?index=0#ch0", "zlg://ZCAN_USBCANFD_200U?index=0#ch1")]
    public void Dispose_While_Receiving_Does_Not_Throw_And_Does_Not_Report_A_Fault(string rxEndpoint, string txEndpoint)
    {
        var reported = new List<Exception>();
        var frames = Enumerable.Range(0, 64)
            .Select(i => CanFrame.Classic(0x100 + i, new byte[] { (byte)i }))
            .ToArray();

        // The interleaving is timing dependent, so repeat it. The burst keeps the poll loop busy
        // while the bus is disposed.
        for (var i = 0; i < 200; i++)
        {
            var rx = CanBus.Open(rxEndpoint, Configure);
            var tx = CanBus.Open(txEndpoint, Configure);
            rx.FaultOccurred += (_, ex) => { lock (reported) reported.Add(ex); };
            rx.BackgroundExceptionOccurred += (_, ex) => { lock (reported) reported.Add(ex); };

            tx.Transmit(frames);

            var disposeRx = () => rx.Dispose();
            disposeRx.Should().NotThrow();
            tx.Dispose();
        }

        lock (reported) reported.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Terminal_Receive_Fault_Preserves_Buffer_After_Poll_Stop(bool dispose)
    {
        const string endpoint = "zlg://ZCAN_USBCANFD_200U?index=97#ch0";
        var allocator = new CountingBufferAllocator();
        var failure = new InvalidOperationException("Injected receive fault");
        using var rx = CanBus.Open(endpoint, cfg =>
        {
            Configure(cfg);
            cfg.SetWorkMode(ChannelWorkMode.Echo).BufferAllocator(allocator);
            cfg.ExceptionPolicy(new CanExceptionPolicy { SubscriberCallbackSeverity = CanExceptionSeverity.Fault });
        });
        var poll = (Task)typeof(ZlgCanBus).GetField("_pollTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(rx)!;
        rx.FrameObserved += (_, frame) =>
        {
            if (frame.CanFrame.ID == 0x106) throw failure;
        };

        rx.Transmit(CanFrame.Classic(0x105, new byte[] { 1 })).Should().Be(1);
        rx.Transmit(CanFrame.Classic(0x106, new byte[] { 2 })).Should().Be(1);
        var token = TestContext.Current.CancellationToken;
        var completed = await Task.WhenAny(poll, Task.Delay(TimeSpan.FromSeconds(5), token));
        if (completed != poll)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("The ZLG receive loop did not stop after the terminal fault.");
        }
        await poll;
        allocator.Outstanding.Should().Be(1, "the receiver stopped without disposing the queued first frame");

        if (dispose)
        {
            rx.Dispose();
        }
        else
        {
            var frame = (await rx.ReceiveAsync(1, 0, token)).Should().ContainSingle().Which.CanFrame;
            try { frame.ID.Should().Be(0x105); }
            finally { frame.Dispose(); }
            Func<Task> read = () => rx.ReceiveAsync(1, 0, token);
            (await read.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        }
        allocator.Outstanding.Should().Be(0);
    }

    private static void Configure(CanKit.Abstractions.API.Common.IBusInitOptionsConfigurator cfg)
        => cfg.SetProtocolMode(CanProtocolMode.Can20).Baud(500_000);
}
#endif
