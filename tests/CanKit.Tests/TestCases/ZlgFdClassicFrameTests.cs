#if FAKE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Adapter.ZLG.Native;
using CanKit.Adapter.ZLG.Options;
using CanKit.Adapter.ZLG.Transceivers;
using CanKit.Core;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

/// <summary>
/// A ZLG channel opened in CAN FD mode still has to send and receive classic frames
/// (issue #100). zlgcan uses ZCAN_Transmit / ZCAN_Receive for them, next to the FD calls.
/// </summary>
public class ZlgFdClassicFrameTests
{
    private const string Ch0 = "zlg://ZCAN_USBCANFD_200U?index=0#ch0";
    private const string Ch1 = "zlg://ZCAN_USBCANFD_200U?index=0#ch1";

    [Fact]
    public void Single_Classic_Frame_Is_Sent_And_Received_On_Fd_Channels()
    {
        using var rx = CanBus.Open(Ch0, ConfigureFd);
        using var tx = CanBus.Open(Ch1, ConfigureFd);

        tx.Transmit(CanFrame.Classic(0x123, new byte[] { 1, 2, 3 })).Should().Be(1);

        var got = rx.Receive(1, 1000).ToList();
        got.Should().HaveCount(1);
        got[0].CanFrame.FrameKind.Should().Be(CanFrameType.Can20);
        got[0].CanFrame.ID.Should().Be(0x123);
        got[0].CanFrame.Data.ToArray().Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mixed_Batch_Sends_Every_Frame_In_Order(bool asEnumerable)
    {
        using var rx = OpenRxForDirectReceive();
        using var tx = CanBus.Open(Ch1, ConfigureFd);

        // Runs of both kinds, including one longer than a native batch.
        var frames = new List<CanFrame>();
        var id = 0x100;
        void Add(bool fd, int n)
        {
            for (var i = 0; i < n; i++, id++)
                frames.Add(fd
                    ? CanFrame.Fd(id, new byte[] { (byte)id, 0x55 })
                    : CanFrame.Classic(id, new byte[] { (byte)id }));
        }
        Add(fd: false, 1);
        Add(fd: true, 2);
        Add(fd: false, ZLGCAN.BATCH_COUNT + 3);
        Add(fd: true, ZLGCAN.BATCH_COUNT + 1);
        Add(fd: false, 1);

        var sent = asEnumerable
            ? tx.Transmit((IEnumerable<CanFrame>)frames)
            : tx.Transmit(frames.ToArray());
        sent.Should().Be(frames.Count);

        // Read through the transceiver so the order is the driver's, not the poll loop's.
        var got = new ZlgCanFdTransceiver()
            .Receive((ICanBus<IBusRTOptionsConfigurator>)rx, frames.Count, 1000)
            .ToList();
        got.Select(g => g.CanFrame.ID).Should().BeEquivalentTo(frames.Select(f => f.ID));
        got.Select(g => (g.CanFrame.ID, g.CanFrame.FrameKind))
            .Should().BeEquivalentTo(frames.Select(f => (f.ID, f.FrameKind)));
        // Within one kind the driver queue keeps the transmit order.
        foreach (var kind in new[] { CanFrameType.Can20, CanFrameType.CanFd })
        {
            got.Where(g => g.CanFrame.FrameKind == kind).Select(g => g.CanFrame.ID)
                .Should().Equal(frames.Where(f => f.FrameKind == kind).Select(f => f.ID));
        }
    }

    [Fact]
    public void Bus_Receive_Delivers_Classic_And_Fd_Frames_On_Fd_Channel()
    {
        using var rx = CanBus.Open(Ch0, ConfigureFd);
        using var tx = CanBus.Open(Ch1, ConfigureFd);

        tx.Transmit(new[]
        {
            CanFrame.Classic(0x201, new byte[] { 1 }),
            CanFrame.Fd(0x202, new byte[12]),
            CanFrame.Classic(0x203, new byte[] { 3 }),
        }).Should().Be(3);

        var got = rx.Receive(3, 1000).ToList();
        got.Select(g => (g.CanFrame.ID, g.CanFrame.FrameKind)).Should().BeEquivalentTo(new[]
        {
            (0x201, CanFrameType.Can20),
            (0x202, CanFrameType.CanFd),
            (0x203, CanFrameType.Can20),
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Receive_Of_More_Than_One_Native_Batch_Stays_Inside_The_Buffer(bool fd)
    {
        using var rx = OpenRxForDirectReceive();
        using var tx = CanBus.Open(Ch1, ConfigureFd);

        var total = ZLGCAN.BATCH_COUNT * 2 + 5;
        var frames = Enumerable.Range(0, total)
            .Select(i => fd ? CanFrame.Fd(0x300 + i, new byte[] { 1 }) : CanFrame.Classic(0x300 + i, new byte[] { 1 }))
            .ToArray();
        tx.Transmit(frames).Should().Be(total);

        var got = new ZlgCanFdTransceiver()
            .Receive((ICanBus<IBusRTOptionsConfigurator>)rx, total, 1000)
            .ToList();
        got.Select(g => g.CanFrame.ID).Should().Equal(frames.Select(f => f.ID));
    }

    [Fact]
    public void Receive_Yields_At_Most_Count_And_Keeps_The_Rest_For_The_Next_Call()
    {
        using var rx = OpenRxForDirectReceive();
        using var tx = CanBus.Open(Ch1, ConfigureFd);
        var bus = (ICanBus<IBusRTOptionsConfigurator>)rx;
        var transceiver = new ZlgCanFdTransceiver();

        tx.Transmit(new[]
        {
            CanFrame.Classic(0x401, new byte[] { 1 }),
            CanFrame.Fd(0x402, new byte[] { 2 }),
            CanFrame.Classic(0x403, new byte[] { 3 }),
        }).Should().Be(3);

        // Both queues hold frames, yet a single frame is asked for.
        transceiver.Receive(bus, 1, 1000).ToList().Should().HaveCount(1);
        // A consumer that stops early must not lose frames already read from the driver.
        transceiver.Receive(bus, 1, 1000).Take(1).ToList().Should().HaveCount(1);
        transceiver.Receive(bus, 5, 200).ToList().Should().HaveCount(1);
    }

    [Fact]
    public void Receive_Keeps_Bus_Order_Across_Native_Batches()
    {
        using var rx = OpenRxForDirectReceive();
        using var tx = CanBus.Open(Ch1, ConfigureFd);
        var bus = (ICanBus<IBusRTOptionsConfigurator>)rx;
        var transceiver = new ZlgCanFdTransceiver();

        // More older classic frames than one request takes, followed by newer FD frames.
        const int n = ZLGCAN.BATCH_COUNT + 36;
        var classic = Enumerable.Range(0, n).Select(i => CanFrame.Classic(0x100 + i, new byte[] { 1 })).ToArray();
        var fd = Enumerable.Range(0, n).Select(i => CanFrame.Fd(0x500 + i, new byte[] { 2 })).ToArray();
        tx.Transmit(classic).Should().Be(n);
        Thread.Sleep(5);
        tx.Transmit(fd).Should().Be(n);

        var got = new List<CanReceiveData>();
        while (got.Count < 2 * n)
        {
            var batch = transceiver.Receive(bus, 64, 200).ToList();
            batch.Should().NotBeEmpty();
            got.AddRange(batch);
        }

        got.Select(g => g.CanFrame.ID).Should().Equal(classic.Concat(fd).Select(f => f.ID));
    }

    [Theory]
    [InlineData(TransceiverKind.Classic)]
    [InlineData(TransceiverKind.Fd)]
    [InlineData(TransceiverKind.Merge)]
    public async Task Receive_Timeout_Is_A_Total_Budget(TransceiverKind kind)
    {
        var endpoint = kind == TransceiverKind.Merge ? "zlg://ZCAN_PCIE_CANFD_200U?index=0#ch0" : Ch0;
        using var rx = CanBus.Open(endpoint,
            kind == TransceiverKind.Fd ? ConfigureFd : cfg => cfg.SetProtocolMode(CanProtocolMode.Can20).Baud(500_000));
        ITransceiver transceiver = kind switch
        {
            TransceiverKind.Classic => new ZlgCanClassicTransceiver(),
            TransceiverKind.Fd => new ZlgCanFdTransceiver(),
            _ => new ZlgCanMergeTransceiver(),
        };

        var watch = Stopwatch.StartNew();
        var receive = Task.Run(() =>
            transceiver.Receive((ICanBus<IBusRTOptionsConfigurator>)rx, 5, 200).ToList());
        var finished = await Task.WhenAny(receive,
            Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        finished.Should().BeSameAs(receive, "an elapsed timeout must end the call");
        (await receive).Should().BeEmpty();
        watch.ElapsedMilliseconds.Should().BeGreaterThanOrEqualTo(150);
    }

    [Fact]
    public void Periodic_Classic_Frame_Is_Accepted_On_Fd_Channel()
    {
        using var tx = CanBus.Open(Ch1, ConfigureFd);

        var start = () =>
        {
            using var periodic = tx.TransmitPeriodic(
                CanFrame.Classic(0x321, new byte[] { 1 }),
                new PeriodicTxOptions(TimeSpan.FromMilliseconds(10)));
        };
        start.Should().NotThrow();
    }

    private static void ConfigureFd(IBusInitOptionsConfigurator cfg)
        => cfg.SetProtocolMode(CanProtocolMode.CanFd).Fd(500_000, 2_000_000);

    /// <summary>
    /// Opens the receiving bus for tests that read the driver queues through their own
    /// transceiver. The bus poll loop would consume the same queues, so it is put to sleep:
    /// after its first empty check it waits for the (long) polling interval.
    /// </summary>
    private static ICanBus OpenRxForDirectReceive()
    {
        var rx = CanBus.Open(Ch0, cfg =>
        {
            ConfigureFd(cfg);
            ((ZlgBusInitConfigurator)cfg).PollingInterval(60_000);
        });
        // Let the poll loop finish its first check of the still empty queues.
        Thread.Sleep(100);
        return rx;
    }

    public enum TransceiverKind
    {
        Classic,
        Fd,
        Merge
    }
}
#endif
