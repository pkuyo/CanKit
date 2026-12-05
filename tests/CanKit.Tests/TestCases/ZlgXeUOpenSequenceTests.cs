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
using CanKit.Adapter.ZLG.Definitions;
using CanKit.Adapter.ZLG.Native;
using CanKit.Adapter.ZLG.Providers;
using CanKit.Core;
using CanKit.Core.Diagnostics;
using CanKit.Core.Exceptions;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

/// <summary>
/// The USBCAN-xE-U family is opened without work_mode, so an echo can only come from the
/// per-frame transmit type, and a channel serves one bus at a time.
/// </summary>
public class ZlgXeUOpenSequenceTests
{
    private const string Endpoint = "zlg://ZCAN_USBCAN_2E_U?index=0#ch0";
    private const string OtherChannel = "zlg://ZCAN_USBCAN_2E_U?index=0#ch1";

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
    public void Periodic_Transmit_Does_Not_Use_The_Unsupported_Apply_Command()
    {
        using var bus = (CanKit.Adapter.ZLG.ZlgCanBus)CanBus.Open(Endpoint, ConfigureEcho);

        var start = () => bus.TransmitPeriodic(
            CanFrame.Classic(0x321, new byte[] { 0xAA }),
            new PeriodicTxOptions(TimeSpan.FromMilliseconds(100)));

        var periodic = start.Should().NotThrow().Which;
        var channel = bus.Handle.DangerousGetHandle();
        ZLGCAN.IsAutoSendEnabled(channel, 0).Should().BeTrue();

        periodic.Dispose();

        ZLGCAN.IsAutoSendEnabled(channel, 0).Should().BeFalse();
    }

    [Fact]
    public void Disposing_A_Stopped_Periodic_Transmit_Does_Not_Free_A_Reused_Index()
    {
        using var bus = (CanKit.Adapter.ZLG.ZlgCanBus)CanBus.Open(Endpoint, ConfigureEcho);
        var channel = bus.Handle.DangerousGetHandle();
        var options = new PeriodicTxOptions(TimeSpan.FromMilliseconds(100));

        var first = bus.TransmitPeriodic(CanFrame.Classic(0x321, new byte[] { 1 }), options);
        first.Stop();
        using var second = bus.TransmitPeriodic(CanFrame.Classic(0x322, new byte[] { 2 }), options);
        first.Dispose();

        // The second transmit took over index 0, so a third one must get its own slot.
        using var third = bus.TransmitPeriodic(CanFrame.Classic(0x323, new byte[] { 3 }), options);
        ZLGCAN.IsAutoSendEnabled(channel, 1).Should().BeTrue();

        third.Dispose();
        ZLGCAN.IsAutoSendEnabled(channel, 1).Should().BeFalse();
        ZLGCAN.IsAutoSendEnabled(channel, 0).Should().BeTrue("the second transmit is still running");
    }

    [Fact]
    public void Periodic_Transmit_Created_Through_The_Public_Constructor_Is_Owned_By_The_Bus()
    {
        var bus = (CanKit.Adapter.ZLG.ZlgCanBus)CanBus.Open(Endpoint, ConfigureEcho);
        var channel = bus.Handle.DangerousGetHandle();
        var options = new PeriodicTxOptions(TimeSpan.FromMilliseconds(100));

        var direct = new CanKit.Adapter.ZLG.Utils.ZlgPeriodicTx(
            bus, CanFrame.Classic(0x321, new byte[] { 1 }), options);
        var update = () => direct.Update(period: TimeSpan.FromMilliseconds(200));
        update.Should().NotThrow();

        // Stopping releases its index, so the next transmit can take slot 0 again.
        direct.Dispose();
        ZLGCAN.IsAutoSendEnabled(channel, 0).Should().BeFalse();
        var second = new CanKit.Adapter.ZLG.Utils.ZlgPeriodicTx(
            bus, CanFrame.Classic(0x322, new byte[] { 2 }), options);
        ZLGCAN.IsAutoSendEnabled(channel, 0).Should().BeTrue();

        // Closing the bus must also stop a directly constructed transmit.
        bus.Dispose();
        ZLGCAN.IsAutoSendEnabled(channel, 0).Should().BeFalse();
        second.Dispose();
    }

    [Fact]
    public void Disposing_A_Bus_Stops_Periodic_Transmit_Before_Reopening_The_Channel()
    {
        var first = (CanKit.Adapter.ZLG.ZlgCanBus)CanBus.Open(Endpoint, ConfigureEcho);
        var oldPeriodic = first.TransmitPeriodic(
            CanFrame.Classic(0x321, new byte[] { 0xAA }),
            new PeriodicTxOptions(TimeSpan.FromMilliseconds(100)));
        var oldChannel = first.Handle.DangerousGetHandle();
        ZLGCAN.IsAutoSendEnabled(oldChannel, 0).Should().BeTrue();

        first.Dispose();
        ZLGCAN.IsAutoSendEnabled(oldChannel, 0).Should().BeFalse();

        var updateOldPeriodic = () => oldPeriodic.Update(period: TimeSpan.FromMilliseconds(200));
        updateOldPeriodic.Should().Throw<CanBusDisposedException>();

        using var reopened = CanBus.Open(Endpoint, ConfigureEcho);
        var disposeOldPeriodic = () => oldPeriodic.Dispose();
        disposeOldPeriodic.Should().NotThrow();

        reopened.Transmit(new[] { CanFrame.Classic(0x322, new byte[] { 8 }) }).Should().Be(1);
        reopened.Receive(1, 2000).Should().ContainSingle();
    }

    [Fact]
    public void Only_Models_With_Hardware_AutoSend_Advertise_CyclicTx()
    {
        new USBCANEProvider(ZlgDeviceType.ZCAN_USBCAN_2E_U).StaticFeatures
            .HasFlag(CanFeature.CyclicTx).Should().BeTrue();
        new USBCANEProvider(ZlgDeviceType.ZCAN_USBCAN_4E_U).StaticFeatures
            .HasFlag(CanFeature.CyclicTx).Should().BeTrue();
        new USBCANEProvider(ZlgDeviceType.ZCAN_USBCAN_8E_U).StaticFeatures
            .HasFlag(CanFeature.CyclicTx).Should().BeTrue();

        new USBCANEProvider(ZlgDeviceType.ZCAN_USBCAN_E_U).StaticFeatures
            .HasFlag(CanFeature.CyclicTx).Should().BeFalse();
        new USBCANEProvider(ZlgDeviceType.ZCAN_PCI5010U).StaticFeatures
            .HasFlag(CanFeature.CyclicTx).Should().BeFalse();
        new USBCANEProvider(ZlgDeviceType.ZCAN_PCI5020U).StaticFeatures
            .HasFlag(CanFeature.CyclicTx).Should().BeFalse();
    }

    [Fact]
    public void Opening_The_Same_Channel_Twice_Throws_And_Leaves_The_First_Bus_Running()
    {
        var first = CanBus.Open(Endpoint, ConfigureEcho);

        Action reopen = () => { using var duplicate = CanBus.Open(Endpoint, ConfigureEcho); };
        reopen.Should().Throw<CanBusCreationException>().WithMessage("*already open or still stopping*");

        first.Transmit(new[] { CanFrame.Classic(0x321, new byte[] { 9 }) }).Should().Be(1);
        var received = first.Receive(1, 2000).ToList();
        received.Should().ContainSingle();
        received[0].CanFrame.ID.Should().Be(0x321);

        first.Dispose();
        using var reopened = CanBus.Open(Endpoint, ConfigureEcho);
        reopened.Transmit(new[] { CanFrame.Classic(0x322, new byte[] { 9 }) }).Should().Be(1);
        reopened.Receive(1, 2000).Should().ContainSingle();
    }

    [Fact]
    public void Closing_The_Last_Bus_While_Another_Channel_Opens_Leaves_The_New_Bus_Running()
    {
        // The interleaving is timing dependent, so repeat it.
        for (var i = 0; i < 100; i++)
        {
            var old = CanBus.Open(Endpoint, ConfigureEcho);
            ICanBus? fresh = null;

            Parallel.Invoke(
                () => old.Dispose(),
                () => fresh = CanBus.Open(OtherChannel, ConfigureEcho));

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
            using var second = CanBus.Open(OtherChannel, ConfigureEcho);

            Parallel.Invoke(() => first.Dispose(), () => first.Dispose());

            second.Transmit(new[] { CanFrame.Classic(0x300 + i, new byte[] { 7 }) }).Should().Be(1);
            second.Receive(1, 2000).Should().ContainSingle();

            using var reopened = CanBus.Open(Endpoint, ConfigureEcho);
            Action duplicate = () => { using var bus = CanBus.Open(Endpoint, ConfigureEcho); };
            duplicate.Should().Throw<CanBusCreationException>();
        }
    }

    [Fact]
    public void Parallel_First_Opens_Share_One_Open_Device()
    {
        for (var i = 0; i < 50; i++)
        {
            ICanBus? first = null;
            ICanBus? other = null;
            Parallel.Invoke(
                () => first = CanBus.Open(Endpoint, ConfigureEcho),
                () => other = CanBus.Open(OtherChannel, ConfigureEcho));

            other!.Dispose();

            using var last = first!;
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
