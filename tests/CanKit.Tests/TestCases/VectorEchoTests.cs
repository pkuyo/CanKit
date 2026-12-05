#if FAKE
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core;
using CanKit.Tests.Utils;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

/// <summary>
/// Echo mode on the Vector adapter, Classic and FD transceivers, run against the FAKE XL driver.
/// With echo enabled the driver's transmit acknowledgements come back as echo frames, without it
/// they are dropped.
/// </summary>
public class VectorEchoTests
{
    private const string EndpointA = "vector://virtual/0";
    private const string EndpointB = "vector://virtual/1";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Echo_Mode_Delivers_Own_Frames_As_Echo(bool fd)
    {
        using var peer = CanBus.Open(EndpointB, cfg => Configure(cfg, fd, ChannelWorkMode.Normal));
        using var bus = CanBus.Open(EndpointA, cfg => Configure(cfg, fd, ChannelWorkMode.Echo));

        bus.Transmit(CanFrame.Classic(0x123, new byte[] { 1, 2, 3 })).Should().Be(1);

        var received = await bus.ReceiveAsync(1, 2000, TestContext.Current.CancellationToken);
        var echo = received.Should().ContainSingle().Which;
        echo.IsEcho.Should().BeTrue();
        echo.CanFrame.ID.Should().Be(0x123);
        echo.CanFrame.Data.ToArray().Should().Equal(1, 2, 3);

        // The peer sees the frame as ordinary received traffic.
        var onPeer = await peer.ReceiveAsync(1, 2000, TestContext.Current.CancellationToken);
        onPeer.Should().ContainSingle().Which.IsEcho.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Echo_Mode_Keeps_Frames_From_Other_Nodes_Separate_From_Echo(bool fd)
    {
        using var peer = CanBus.Open(EndpointB, cfg => Configure(cfg, fd, ChannelWorkMode.Normal));
        using var bus = CanBus.Open(EndpointA, cfg => Configure(cfg, fd, ChannelWorkMode.Echo));

        bus.Transmit(CanFrame.Classic(0x100, new byte[] { 0xA })).Should().Be(1);
        peer.Transmit(CanFrame.Classic(0x200, new byte[] { 0xB })).Should().Be(1);

        var received = await bus.ReceiveAsync(2, 2000, TestContext.Current.CancellationToken);
        received.Should().HaveCount(2);
        received[0].IsEcho.Should().BeTrue();
        received[0].CanFrame.ID.Should().Be(0x100);
        received[1].IsEcho.Should().BeFalse();
        received[1].CanFrame.ID.Should().Be(0x200);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_Echo_Mode_Own_Frames_Are_Not_Delivered(bool fd)
    {
        using var peer = CanBus.Open(EndpointB, cfg => Configure(cfg, fd, ChannelWorkMode.Normal));
        using var bus = CanBus.Open(EndpointA, cfg => Configure(cfg, fd, ChannelWorkMode.Normal));

        bus.Transmit(CanFrame.Classic(0x100, new byte[] { 0xA })).Should().Be(1);
        peer.Transmit(CanFrame.Classic(0x200, new byte[] { 0xB })).Should().Be(1);

        // The own frame was acknowledged first; it must not show up ahead of the peer's frame.
        var received = await bus.ReceiveAsync(1, 2000, TestContext.Current.CancellationToken);
        var frame = received.Should().ContainSingle().Which;
        frame.IsEcho.Should().BeFalse();
        frame.CanFrame.ID.Should().Be(0x200);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dropped_Acknowledgements_Do_Not_Leak_Pooled_Buffers(bool fd)
    {
        var allocator = new CountingBufferAllocator();
        using var peer = CanBus.Open(EndpointB, cfg => Configure(cfg, fd, ChannelWorkMode.Normal));
        using var bus = CanBus.Open(EndpointA, cfg =>
        {
            Configure(cfg, fd, ChannelWorkMode.Normal);
            cfg.BufferAllocator(allocator);
        });

        bus.Transmit(CanFrame.Classic(0x100, new byte[] { 0xA })).Should().Be(1);
        peer.Transmit(CanFrame.Classic(0x200, new byte[] { 0xB })).Should().Be(1);

        var received = await bus.ReceiveAsync(1, 2000, TestContext.Current.CancellationToken);
        received.Should().ContainSingle().Which.CanFrame.ID.Should().Be(0x200);
        foreach (var data in received) data.CanFrame.Dispose();

        allocator.Outstanding.Should().Be(0, "the acknowledgement of the own frame must not keep a rented buffer");
    }

    private static void Configure(IBusInitOptionsConfigurator cfg, bool fd, ChannelWorkMode mode)
    {
        if (fd)
            cfg.SetProtocolMode(CanProtocolMode.CanFd).Fd(500_000, 2_000_000);
        else
            cfg.SetProtocolMode(CanProtocolMode.Can20).Baud(500_000);
        cfg.SetWorkMode(mode).SetAsyncBufferCapacity(256);
    }
}
#endif
