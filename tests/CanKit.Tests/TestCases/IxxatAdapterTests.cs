#if FAKE
using System.Buffers;
using System.Threading;
using CanKit.Abstractions.SPI.Common;
using System;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Adapter.Ixxat.Native;
using CanKit.Core;
using CanKit.Core.Definitions;
using CanKit.Core.Exceptions;
using System.Linq;
using CanKit.Core.Endpoints;
using Xunit;

namespace CanKit.Tests.TestCases;

public class IxxatAdapterTests
{
    [Fact]
    public void Discovery_returns_each_CAN_controller_on_the_device()
    {
        var endpoints = BusEndpointEntry.Enumerate("ixxat").Select(e => e.Endpoint);
        Assert.Equal(new[] { "ixxat://0/0", "ixxat://0/1" }, endpoints);
    }

    [Fact]
    public void Classic_receives_extended_frames_on_the_selected_peer()
    {
        using var tx = CanBus.Open("ixxat://0/0", cfg => cfg.Baud(500_000));
        using var rx = CanBus.Open("ixxat://0/1", cfg => cfg.Baud(500_000));
        Assert.Equal(1, tx.Transmit(CanFrame.Classic(0x18FF0123, new byte[] { 0x37, 0x55 }, true)));
        using var frame = Assert.Single(rx.Receive(1, 1000)).CanFrame;
        Assert.Equal(0x18FF0123, frame.ID);
        Assert.True(frame.IsExtendedFrame);
        Assert.Equal(new byte[] { 0x37, 0x55 }, frame.Data.ToArray());
    }

    [Fact]
    public void Fd_handles_64_byte_BRS_and_classic_remote_in_the_same_batch()
    {
        using var tx = CanBus.Open("ixxat://0/1", cfg => cfg.Fd(500_000, 2_000_000));
        using var rx = CanBus.Open("ixxat://0/0", cfg => cfg.Fd(500_000, 2_000_000));
        var payload = Enumerable.Range(1, 64).Select(n => (byte)n).ToArray();
        Assert.Equal(2, tx.Transmit(new[]
        {
            CanFrame.Fd(0x123, payload, BRS: true, ESI: true),
            CanFrame.Classic(0x456, isRemoteFrame: true)
        }));
        var frames = rx.Receive(2, 1000).ToArray();
        Assert.Equal(2, frames.Length);
        using var fd = frames[0].CanFrame;
        Assert.Equal(15, fd.Dlc);
        Assert.True(fd.BitRateSwitch);
        Assert.True(fd.ErrorStateIndicator);
        Assert.Equal(payload, fd.Data.ToArray());
        using var remote = frames[1].CanFrame;
        Assert.True(remote.IsRemoteFrame);
        Assert.Equal(0x456, remote.ID);
    }

    [Theory]
    [InlineData(true, true, new int[] { 0x105, 0x207 })]
    [InlineData(true, false, new int[] { 0x105, 0x106, 0x207 })]
    [InlineData(false, true, new int[] { 0x105, 0x405, 0x207 })]
    [InlineData(false, false, new int[] { 0x105, 0x106, 0x405, 0x300, 0x207 })]
    public void Explicit_software_rules_restrict_the_configured_filter(
        bool configuredRules, bool explicitRules, int[] expected)
    {
        var filter = new CanFilter();
        if (configuredRules)
        {
            filter.FilterRules.Add(new FilterRule.Range(0x100, 0x10F));
            filter.FilterRules.Add(new FilterRule.Range(0x200, 0x20F));
        }

        if (explicitRules)
        {
            filter.SoftwareFilterRules.Add(new FilterRule.Mask(0x105, 0x7FF));
            filter.SoftwareFilterRules.Add(new FilterRule.Mask(0x405, 0x7FF));
            filter.SoftwareFilterRules.Add(new FilterRule.Mask(0x207, 0x7FF));
        }

        using var tx = CanBus.Open("ixxat://0/1");
        using var rx = CanBus.Open("ixxat://0/0", cfg => cfg.SetFilter(filter));
        var ids = new[] { 0x105, 0x106, 0x405, 0x300, 0x207 };
        Assert.Equal(ids.Length, tx.Transmit(ids.Select(id => CanFrame.Classic(id)).ToArray()));

        // The last frame matches both groups. Read through it so the negative cases
        // are checked in FIFO order without relying on a delay to detect extra frames.
        var received = new System.Collections.Generic.List<int>();
        for (var i = 0; i < ids.Length; i++)
        {
            using var frame = Assert.Single(rx.Receive(1, 2000)).CanFrame;
            received.Add(frame.ID);
            if (frame.ID == 0x207) break;
        }

        Assert.Equal(expected, received);
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(2, false, true)]
    [InlineData(0, true, false)]
    public void Clearing_FIFO_preserves_timestamp_control_messages(int wrapCount, bool clockReset, bool restart)
    {
        using var rx = CanBus.Open("ixxat://0/0");
        var before = new VciMessage { Id = 0x101, Time = uint.MaxValue };
        var after = new VciMessage { Id = 0x103, Time = 3 };

        // The receive loop synchronously invokes the observer outside its I/O lock,
        // so only the explicit drain can consume the queued control message.
        void Drain(object? sender, CanReceiveDataView frame)
        {
            rx.FrameObserved -= Drain;
            VciChannel.Inject(0, new VciMessage
            {
                Type = clockReset ? VciMessage.TimeReset : VciMessage.TimeOverrun,
                Id = (uint)wrapCount
            });
            VciChannel.Inject(0, new VciMessage { Id = 0x102, Time = 1 });
            if (restart) rx.Reset();
            else rx.ClearBuffer();
            VciChannel.Inject(0, after);
        }

        rx.FrameObserved += Drain;
        if (clockReset)
            VciChannel.Inject(0, new VciMessage { Type = VciMessage.TimeOverrun, Id = 1 });
        VciChannel.Inject(0, before);
        var received = Assert.Single(rx.Receive(1, 2000));
        using var receivedFrame = received.CanFrame;
        Assert.Equal(0x103, receivedFrame.ID);
        var expectedCounter = ((long)wrapCount << 32) + after.Time;
        Assert.Equal(TimeSpan.FromTicks(expectedCounter * TimeSpan.TicksPerMillisecond), received.ReceiveTimestamp);
    }

    [Fact]
    public void Unsupported_classic_bitrate_is_rejected_before_claiming_the_channel()
    {
        Assert.Throws<CanBusConfigurationException>(() =>
        {
            using var invalid = CanBus.Open("ixxat://0/0", cfg => cfg.Baud(123456));
        });
        using var valid = CanBus.Open("ixxat://0/0", cfg => cfg.Baud(125_000));
        Assert.Throws<InvalidOperationException>(() => valid.Transmit(CanFrame.Fd(0x71)));
    }

    [Fact]
    public void Invalid_frame_in_a_batch_does_not_send_the_valid_prefix()
    {
        using var tx = CanBus.Open("ixxat://0/0");
        using var rx = CanBus.Open("ixxat://0/1");
        Assert.Throws<InvalidOperationException>(() =>
            tx.Transmit(new[] { CanFrame.Classic(0x10), CanFrame.Fd(0x20) }));
        tx.Transmit(CanFrame.Classic(0x30));
        using var first = Assert.Single(rx.Receive(1, 1000)).CanFrame;
        Assert.Equal(0x30, first.ID);
    }

    [Theory]
    [InlineData("ixxat://0/0", -1)]
    [InlineData("ixxat://0/0/1", 0)]
    [InlineData("ixxat://1/-1", 0)]
    [InlineData("ixxat://sensor/1", 0)]
    public void Invalid_address_or_channel_override_is_a_configuration_error(string endpoint, int channel)
    {
        Assert.Throws<CanBusConfigurationException>(() =>
        {
            using var invalid = CanBus.Open(endpoint, cfg => cfg.UseChannelIndex(channel));
        });
    }

    [Fact]
    public void Received_frames_use_the_configured_buffer_allocator()
    {
        var allocator = new CountingBufferAllocator();
        using var tx = CanBus.Open("ixxat://0/1", cfg => cfg.Fd(500_000, 2_000_000));
        var filter = new CanFilter();
        filter.SoftwareFilterRules.Add(new FilterRule.Range(0x101, 0x103));
        using (var rx = CanBus.Open("ixxat://0/0", cfg => cfg.Fd(500_000, 2_000_000)
                   .BufferAllocator(allocator).SetFilter(filter)))
        {
            // Dropped by the software filter after decoding.
            VciChannel.Inject(0, new VciMessage { Id = 0x100, Flags = 1 });
            Assert.Equal(3, tx.Transmit(new[]
            {
                CanFrame.Classic(0x101, new byte[] { 0x11 }),
                CanFrame.Fd(0x102, Enumerable.Range(1, 12).Select(n => (byte)n).ToArray(), BRS: true),
                CanFrame.Classic(0x103, isRemoteFrame: true)
            }));

            var frames = rx.Receive(3, 2000).ToArray();
            Assert.Equal(3, frames.Length);
            Assert.Equal(new[] { 0x101, 0x102, 0x103 }, frames.Select(f => f.CanFrame.ID));
            Assert.Equal(new byte[] { 0x11 }, frames[0].CanFrame.Data.ToArray());
            Assert.Equal(Enumerable.Range(1, 12).Select(n => (byte)n), frames[1].CanFrame.Data.ToArray());
            Assert.True(frames[1].CanFrame.BitRateSwitch);
            Assert.True(frames[2].CanFrame.IsRemoteFrame);
            Assert.Equal(0, frames[2].CanFrame.Data.Length);
            Assert.Equal(4, allocator.RentCount);

            foreach (var received in frames) received.CanFrame.Dispose();
        }

        Assert.Equal(allocator.RentCount, allocator.DisposeCount);
    }

    private sealed class CountingBufferAllocator : IBufferAllocator
    {
        private int _rentCount;
        private int _disposeCount;

        public int RentCount => Volatile.Read(ref _rentCount);
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool FrameNeedDispose => true;

        public IMemoryOwner<byte> Rent(int length, bool zeroFill = false)
        {
            Interlocked.Increment(ref _rentCount);
            return new TrackedOwner(length, this);
        }

        private sealed class TrackedOwner(int length, CountingBufferAllocator allocator) : IMemoryOwner<byte>
        {
            private byte[]? _buffer = new byte[length];

            public Memory<byte> Memory => _buffer ?? throw new ObjectDisposedException(nameof(TrackedOwner));

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _buffer, null) != null)
                    Interlocked.Increment(ref allocator._disposeCount);
            }
        }
    }
}
#endif
