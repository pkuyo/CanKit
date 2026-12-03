#if FAKE
using System;
using System.Collections.Generic;
using System.Linq;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core;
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
    public void Empty_Lazy_Sequence_Sends_Nothing()
    {
        using var bus = CanBus.Open(Endpoint, ConfigureEcho);

        bus.Transmit(NoFrames()).Should().Be(0);
    }

    private static IEnumerable<CanFrame> NoFrames()
    {
        yield break;
    }

    private static void ConfigureEcho(IBusInitOptionsConfigurator cfg)
        => cfg.SetProtocolMode(CanProtocolMode.Can20).Baud(500_000).SetWorkMode(ChannelWorkMode.Echo);
}
#endif
