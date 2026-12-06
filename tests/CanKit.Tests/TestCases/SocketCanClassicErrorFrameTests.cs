#if FAKE
using System;
using System.Collections.Concurrent;
using System.Threading;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Adapter.SocketCAN;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

[Trait("Category", "FakeOnly")]
public class SocketCanClassicErrorFrameTests
{
    private static bool IsSocketCanTarget()
        => string.Equals(
            Environment.GetEnvironmentVariable("CANKIT_TEST_ADAPTERS"),
            "CanKit.Adapter.SocketCAN", StringComparison.OrdinalIgnoreCase);

    private static SocketCanBus Open(CanProtocolMode mode, bool errorInfo)
        => SocketCan.Open("vcan0", cfg =>
        {
            if (mode == CanProtocolMode.CanFd)
                cfg.SetProtocolMode(mode).Fd(500_000, 2_000_000);
            else
                cfg.SetProtocolMode(mode).Baud(500_000);

            if (errorInfo)
                cfg.EnableErrorInfo();

            cfg.NetLink(false);
        });

    [Theory]
    [InlineData(CanProtocolMode.Can20)]
    [InlineData(CanProtocolMode.CanFd)]
    public void Received_Error_Frame_Is_Reported_As_Error_And_Not_As_Data(CanProtocolMode mode)
    {
        if (!IsSocketCanTarget())
            return;

        var ct = TestContext.Current.CancellationToken;
        using var tx = Open(mode, errorInfo: false);
        using var rx = Open(mode, errorInfo: true);

        var errors = new BlockingCollection<ICanErrorInfo>();
        var data = new BlockingCollection<CanReceiveData>();
        rx.ErrorFrameReceived += (_, info) => errors.Add(info);
        rx.FrameReceived += (_, rec) => data.Add(rec);

        // CAN_ERR_BUSOFF class in the id, as the kernel reports it.
        var errFrame = mode == CanProtocolMode.CanFd
            ? CanFrame.Fd(0x040, new byte[8], isErrorFrame: true)
            : CanFrame.Classic(0x040, new byte[8], isErrorFrame: true);
        var dataFrame = mode == CanProtocolMode.CanFd
            ? CanFrame.Fd(0x123, new byte[] { 1, 2, 3 })
            : CanFrame.Classic(0x123, new byte[] { 1, 2, 3 });

        tx.Transmit(errFrame).Should().Be(1);
        tx.Transmit(dataFrame).Should().Be(1);

        errors.TryTake(out var info, 3000, ct).Should().BeTrue();
        info!.Frame!.Value.IsErrorFrame.Should().BeTrue();

        // The data frame sent afterwards arrives, the error frame must not have shown up as data.
        data.TryTake(out var first, 3000, ct).Should().BeTrue();
        first!.CanFrame.IsErrorFrame.Should().BeFalse();
        first.CanFrame.ID.Should().Be(0x123);
        data.TryTake(out _, 200, ct).Should().BeFalse();
        errors.TryTake(out _, 200, ct).Should().BeFalse();
    }
}
#endif
