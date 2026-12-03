#if FAKE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core;
using CanKit.Core.Diagnostics;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

/// <summary>
/// The USBCAN-xE-U family is opened without work_mode, so an echo can only come from the
/// per-frame transmit type, and a channel shared by two buses must survive the first close.
/// </summary>
public class ZlgXeUOpenSequenceTests
{
    private const string Endpoint = "zlg://ZCAN_USBCAN_2E_U?index=0#ch0";

    [Fact]
    public void Echo_Mode_Returns_The_Transmitted_Frame()
    {
        using var bus = CanBus.Open(Endpoint, ConfigureEcho);

        bus.Transmit(new[] { CanFrame.Classic(0x123, new byte[] { 1, 2, 3 }) }).Should().Be(1);

        var received = bus.Receive(1, 2000).ToList();
        received.Should().ContainSingle();
        received[0].CanFrame.ID.Should().Be(0x123);
    }

    [Fact]
    public void Closing_One_Bus_Keeps_A_Shared_Channel_Running()
    {
        var first = CanBus.Open(Endpoint, ConfigureEcho);
        using var second = CanBus.Open(Endpoint, ConfigureEcho);

        first.Dispose();

        second.Transmit(new[] { CanFrame.Classic(0x321, new byte[] { 9 }) }).Should().Be(1);
        var received = second.Receive(1, 2000).ToList();
        received.Should().ContainSingle();
        received[0].CanFrame.ID.Should().Be(0x321);
    }

    [Fact]
    public void Closing_A_Bus_While_Another_Opens_Leaves_The_New_Bus_Running()
    {
        // The interleaving is timing dependent, so repeat it.
        for (var i = 0; i < 100; i++)
        {
            var old = CanBus.Open(Endpoint, ConfigureEcho);
            ICanBus? fresh = null;

            Parallel.Invoke(
                () => old.Dispose(),
                () => fresh = CanBus.Open(Endpoint, ConfigureEcho));

            using (fresh)
            {
                fresh!.Transmit(new[] { CanFrame.Classic(0x200 + i, new byte[] { 7 }) }).Should().Be(1);
                fresh.Receive(1, 2000).Should().ContainSingle();
            }
        }
    }

    [Fact]
    public void Disposing_One_Bus_Twice_In_Parallel_Releases_The_Channel_Once()
    {
        for (var i = 0; i < 100; i++)
        {
            var first = CanBus.Open(Endpoint, ConfigureEcho);
            using var second = CanBus.Open(Endpoint, ConfigureEcho);

            Parallel.Invoke(() => first.Dispose(), () => first.Dispose());

            second.Transmit(new[] { CanFrame.Classic(0x300 + i, new byte[] { 7 }) }).Should().Be(1);
            second.Receive(1, 2000).Should().ContainSingle();
        }
    }

    [Fact]
    public void Parallel_First_Opens_Share_One_Open_Device()
    {
        for (var i = 0; i < 50; i++)
        {
            var buses = new ICanBus?[6];
            Parallel.For(0, buses.Length, n => buses[n] = CanBus.Open(Endpoint, ConfigureEcho));

            for (var n = 1; n < buses.Length; n++) buses[n]!.Dispose();

            using var last = buses[0]!;
            last.Transmit(new[] { CanFrame.Classic(0x400 + i, new byte[] { 7 }) }).Should().Be(1);
            last.Receive(1, 2000).Should().ContainSingle();
        }
    }

    [ThreadStatic] private static bool _throwOnPollLoopStopped;

    [Fact]
    public unsafe void Throwing_Log_Handler_Does_Not_Keep_The_Channel_On_The_Bus()
    {
        var handlerField = typeof(CanKitLogger).GetField("_logHandler", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (Action<CanKitLogEntry>)handlerField.GetValue(null)!;
        // Other test classes log concurrently; only this thread's dispose may fail.
        CanKitLogger.Configure(entry =>
        {
            if (_throwOnPollLoopStopped && entry.Message.Contains("Poll loop stopped"))
                throw new InvalidOperationException("log handler failed");
        });
        try
        {
            // Channel 1 keeps the device open, so channel 0 can still be addressed afterwards.
            using var keepDeviceOpen = CanBus.Open("zlg://ZCAN_USBCAN_2E_U?index=0#ch1", ConfigureEcho);
            var bus = (CanKit.Adapter.ZLG.ZlgCanBus)CanBus.Open(Endpoint, ConfigureEcho);
            var channel = bus.Handle;

            _throwOnPollLoopStopped = true;
            try { bus.Dispose(); }
            catch (InvalidOperationException) { /* the handler's failure may surface */ }
            finally { _throwOnPollLoopStopped = false; }

            var frame = new CanKit.Adapter.ZLG.Native.ZLGCAN.ZCAN_Transmit_Data();
            frame.frame.can_id = 0x555;
            frame.frame.can_dlc = 1;
            CanKit.Adapter.ZLG.Native.ZLGCAN.ZCAN_Transmit(channel, &frame, 1)
                .Should().Be(0, "the closed bus must have taken its channel off the bus");
        }
        finally
        {
            CanKitLogger.Configure(previous);
        }
    }

    [Fact]
    public void Empty_Lazy_Sequence_Does_Not_Hide_The_Next_Rejected_Transmit()
    {
        const string marker = "transmit accepted no frames";
        var messages = new List<string>();
        var handlerField = typeof(CanKitLogger).GetField("_logHandler", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (Action<CanKitLogEntry>)handlerField.GetValue(null)!;
        CanKitLogger.Configure(entry =>
        {
            if (entry.Message.Contains(marker)) lock (messages) messages.Add(entry.Message);
        });
        try
        {
            using var bus = CanBus.Open(Endpoint, ConfigureEcho);

            bus.Transmit(NoFrames()).Should().Be(0);
            lock (messages) messages.Should().BeEmpty("an empty sequence is not a rejected transmit");

            // The fake takes a reset channel off the bus, so this frame is really rejected.
            bus.Reset();
            bus.Transmit(new[] { CanFrame.Classic(0x123, new byte[] { 1 }) }).Should().Be(0);
            lock (messages) messages.Should().ContainSingle();
        }
        finally
        {
            CanKitLogger.Configure(previous);
        }
    }

    private static IEnumerable<CanFrame> NoFrames()
    {
        yield break;
    }

    private static void ConfigureEcho(IBusInitOptionsConfigurator cfg)
        => cfg.SetProtocolMode(CanProtocolMode.Can20).Baud(500_000).SetWorkMode(ChannelWorkMode.Echo);
}
#endif
