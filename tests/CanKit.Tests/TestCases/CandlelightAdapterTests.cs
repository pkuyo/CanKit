using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI.Common;
using CanKit.Abstractions.SPI.Registry.Core.Endpoints;
using CanKit.Adapter.Candlelight;
using CanKit.Adapter.Candlelight.Native;
using CanKit.Core;
using CanKit.Core.Exceptions;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

public class CandlelightAdapterTests : IClassFixture<TestCaseProvider>
{
    [Fact]
    public void Native_Layouts_Match_The_Candle_API()
    {
        Marshal.SizeOf<CandleNative.Frame>().Should().Be(24);
        Marshal.OffsetOf<CandleNative.Frame>(nameof(CandleNative.Frame.CanId)).ToInt32().Should().Be(4);
        Marshal.OffsetOf<CandleNative.Frame>(nameof(CandleNative.Frame.Data)).ToInt32().Should().Be(12);
        Marshal.OffsetOf<CandleNative.Frame>(nameof(CandleNative.Frame.TimestampMicroseconds)).ToInt32().Should().Be(20);
        Marshal.SizeOf<CandleNative.Capabilities>().Should().Be(40);
        Marshal.SizeOf<CandleNative.BitTiming>().Should().Be(20);
    }

    [Fact]
    public void ListenOnly_Requires_Channel_Capability()
    {
        var capabilities = FakeCandleApi.DefaultCapabilities;
        capabilities.Feature &= ~(uint)CandleNative.Mode.ListenOnly;
        var api = new FakeCandleApi { ChannelCapabilities = capabilities };
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);

        Action open = () => NewBus(device, provider, 0, ChannelWorkMode.ListenOnly);

        var exception = open.Should().Throw<CanFeatureNotSupportedException>().Which;
        exception.RequestedFeature.Should().Be(CanFeature.ListenOnly);
        exception.AvailableFeatures.Should().NotHaveFlag(CanFeature.ListenOnly);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_Wraps_Candle_Library_Load_Failures(bool wrongBitness)
    {
        Exception loadFailure = wrongBitness
            ? new BadImageFormatException("Candle.dll has the wrong bitness.")
            : new DllNotFoundException("Candle.dll");
        var api = new FakeCandleApi { ScanException = loadFailure };
        var provider = new CandlelightProvider();

        Action open = () => new CandlelightDevice(new CandlelightDeviceOptions(provider), api);

        var exception = open.Should().Throw<CandlelightCanException>().Which;
        exception.InnerException.Should().BeSameAs(loadFailure);
        exception.Message.Should().Contain("Candle.dll");
        exception.Message.Should().Contain("Candlelight USB-CAN driver");
        if (wrongBitness) exception.Message.Should().Contain("invalid or does not match");
    }

    [Fact]
    public void Classic_Frame_Conversion_Preserves_Id_Data_And_Flags()
    {
        var original = CanFrame.Classic(0x123456, new byte[] { 1, 2, 3 }, isExtendedFrame: true);
        var native = CandleFrameConverter.ToNative(original, 1);
        native.CanId.Should().Be(0x80123456);
        native.Channel.Should().Be(1);
        native.Dlc.Should().Be(3);
        var received = CandleFrameConverter.FromNative(native);
        received.ID.Should().Be(original.ID);
        received.IsExtendedFrame.Should().BeTrue();
        received.Data.ToArray().Should().Equal(1, 2, 3);

        var remote = CandleFrameConverter.ToNative(CanFrame.Classic(0x123, isRemoteFrame: true), 0);
        remote.CanId.Should().Be(0x40000123);
        CandleFrameConverter.FromNative(remote).IsRemoteFrame.Should().BeTrue();
        native.Dlc = 9;
        Action invalid = () => CandleFrameConverter.FromNative(native);
        invalid.Should().Throw<InvalidOperationException>();
        Action fd = () => CandleFrameConverter.ToNative(CanFrame.Fd(0x123), 0);
        fd.Should().Throw<NotSupportedException>();
    }

    [Theory]
    [InlineData(0x20u, 0, FrameDirection.Tx)]
    [InlineData(0x02u, 0, FrameDirection.Tx)]
    [InlineData(0x08u, 0x80, FrameDirection.Tx)]
    [InlineData(0x40u, 0, FrameDirection.Unknown)]
    public async Task Error_Frame_Direction_Is_Inferred(uint errorMask, byte protocolFlags, FrameDirection expectedDirection)
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = new CandlelightBus(device,
            new CandlelightBusOptions(provider) { AllowErrorInfo = true }, new CandlelightTransceiver());
        var direction = new TaskCompletionSource<FrameDirection>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.ErrorFrameReceived += (_, info) => direction.TrySetResult(info.Direction);
        var data = new byte[8];
        data[2] = protocolFlags;
        api.Push(new CandleNative.Frame
        {
            EchoId = uint.MaxValue,
            CanId = CandleNative.ErrorId | errorMask,
            Channel = 0,
            Dlc = 8,
            Data = data
        });

        (await Task.WhenAny(direction.Task, Task.Delay(3000))).Should().Be(direction.Task);
        (await direction.Task).Should().Be(expectedDirection);
    }

    [Fact]
    public async Task Device_Overflow_Is_Reported_Without_Changing_Frame_Delivery()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = new CandlelightBus(device,
            new CandlelightBusOptions(provider) { AllowErrorInfo = true }, new CandlelightTransceiver());
        var overflow = new TaskCompletionSource<ICanErrorInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.ErrorFrameReceived += (_, info) => overflow.TrySetResult(info);
        var frame = Frame(0, 0x123);
        frame.Flags = CandleNative.OverflowFlag | 0x80;
        api.Push(frame);

        (await Task.WhenAny(overflow.Task, Task.Delay(3000))).Should().Be(overflow.Task);
        var info = await overflow.Task;
        info.Type.Should().Be(FrameErrorType.Controller);
        info.ControllerStatus.Should().Be(CanControllerStatus.RxOverflow);
        info.Direction.Should().Be(FrameDirection.Rx);
        info.Frame.Should().BeNull();
        var received = await bus.ReceiveAsync(1, 3000);
        received.Should().ContainSingle().Which.CanFrame.ID.Should().Be(0x123);
        received[0].CanFrame.Dispose();
    }

    [Theory]
    [InlineData(false, 0x01)]
    [InlineData(true, 0x80)]
    public async Task Overflow_Requires_Error_Reporting_And_The_Overflow_Flag(bool allowErrorInfo, byte flags)
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = new CandlelightBus(device,
            new CandlelightBusOptions(provider) { AllowErrorInfo = allowErrorInfo }, new CandlelightTransceiver());
        var errors = 0;
        bus.ErrorFrameReceived += (_, _) => Interlocked.Increment(ref errors);
        var frame = Frame(0, 0x123);
        frame.Flags = flags;
        api.Push(frame);

        var received = await bus.ReceiveAsync(1, 3000);
        received.Should().ContainSingle();
        received[0].CanFrame.Dispose();
        Volatile.Read(ref errors).Should().Be(0);
    }

    [Fact]
    public async Task Device_Overflow_On_Suppressed_Echo_Is_Reported()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = new CandlelightBus(device,
            new CandlelightBusOptions(provider) { AllowErrorInfo = true }, new CandlelightTransceiver());
        var overflow = new TaskCompletionSource<ICanErrorInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.ErrorFrameReceived += (_, info) => overflow.TrySetResult(info);
        var frame = Frame(0, 0x123);
        frame.EchoId = 0;
        frame.Flags = CandleNative.OverflowFlag;
        api.Push(frame);

        (await Task.WhenAny(overflow.Task, Task.Delay(3000))).Should().Be(overflow.Task);
        (await overflow.Task).ControllerStatus.Should().Be(CanControllerStatus.RxOverflow);
        (await bus.ReceiveAsync(1, 50)).Should().BeEmpty();
    }

    [Fact]
    public async Task Overflow_Survives_Eviction_And_Clearing_The_Staging_Queue()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = new CandlelightBus(device,
            new CandlelightBusOptions(provider) { AllowErrorInfo = true, AsyncBufferCapacity = 1 }, new CandlelightTransceiver());
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var overflow = new TaskCompletionSource<ICanErrorInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.FrameReceived += (_, _) => { entered.Set(); release.Wait(TimeSpan.FromSeconds(5)); };
        bus.ErrorFrameReceived += (_, info) => overflow.TrySetResult(info);

        try
        {
            bus.Enqueue(Frame(0, 1));
            entered.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
            var flagged = Frame(0, 2);
            flagged.Flags = CandleNative.OverflowFlag;
            bus.Enqueue(flagged);
            bus.Enqueue(Frame(0, 3));
            bus.ClearBuffer();
            release.Set();

            (await Task.WhenAny(overflow.Task, Task.Delay(3000))).Should().Be(overflow.Task);
            var info = await overflow.Task;
            info.Type.Should().Be(FrameErrorType.Controller);
            info.ControllerStatus.Should().Be(CanControllerStatus.RxOverflow);
            info.Direction.Should().Be(FrameDirection.Rx);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task Reader_Uses_Bounded_Read_Timeout_And_Drains_Bursts()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = NewBus(device, provider, 0);
        api.Push(Frame(0, 1));
        api.Push(Frame(0, 2));
        api.Push(Frame(0, 3));

        var received = await bus.ReceiveAsync(3, 3000);

        received.Should().HaveCount(3);
        received[0].CanFrame.ID.Should().Be(1);
        received[1].CanFrame.ID.Should().Be(2);
        received[2].CanFrame.ID.Should().Be(3);
        api.LastReadTimeoutMilliseconds.Should().Be(2);
        foreach (var item in received) item.CanFrame.Dispose();
    }

    [Fact]
    public void Reader_Does_Not_Fault_When_LastError_Is_Cleared_After_Timeout()
    {
        using var lastErrorObserved = new ManualResetEventSlim();
        var api = new FakeCandleApi();
        api.OnLastError = () =>
        {
            api.SetError(0);
            lastErrorObserved.Set();
        };
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = NewBus(device, provider, 0);

        lastErrorObserved.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
        bus.Transmit(CanFrame.Classic(0x123)).Should().Be(1);
        api.Sent.Should().ContainSingle().Which.CanId.Should().Be(0x123);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(27)]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    public void Reader_Does_Not_Fault_When_LastError_Is_Not_A_Read_Error(int error)
    {
        using var nextReadEntered = new ManualResetEventSlim();
        var readCount = 0;
        var api = new FakeCandleApi();
        api.OnLastError = () => api.SetError(error);
        api.OnRead = () =>
        {
            if (Interlocked.Increment(ref readCount) == 2)
                nextReadEntered.Set();
        };
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var firstBus = NewBus(device, provider, 0);
        using var secondBus = NewBus(device, provider, 1);

        nextReadEntered.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
        firstBus.Transmit(CanFrame.Classic(0x123)).Should().Be(1);
        secondBus.Transmit(CanFrame.Classic(0x456)).Should().Be(1);
        api.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task Send_Completes_While_Read_Is_Blocked()
    {
        using var readEntered = new ManualResetEventSlim();
        using var releaseRead = new ManualResetEventSlim();
        var api = new FakeCandleApi { OnRead = () => { readEntered.Set(); releaseRead.Wait(); } };
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = NewBus(device, provider, 0);

        try
        {
            readEntered.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
            var send = Task.Run(() => bus.Transmit(CanFrame.Classic(0x123)));
            (await Task.WhenAny(send, Task.Delay(3000))).Should().Be(send);
            (await send).Should().Be(1);
            api.Sent.Should().ContainSingle().Which.CanId.Should().Be(0x123);
        }
        finally { releaseRead.Set(); }
    }

    [Fact]
    public void Timing_Uses_Requested_Bitrate_And_Sample_Point()
    {
        var timing = CandleTiming.Calculate(FakeCandleApi.DefaultCapabilities, 500_000, 875);
        var quanta = 1 + timing.PropSeg + timing.PhaseSeg1 + timing.PhaseSeg2;
        (16_000_000U / (timing.Brp * quanta)).Should().Be(500_000);
        (1000U * (1 + timing.PropSeg + timing.PhaseSeg1) / quanta).Should().Be(875);

        var fractionalBitrateCapabilities = FakeCandleApi.DefaultCapabilities;
        fractionalBitrateCapabilities.Clock = 48_000_000;
        var fractionalBitrateTiming = CandleTiming.Calculate(fractionalBitrateCapabilities, 83_333, 875);
        var fractionalQuanta = 1 + fractionalBitrateTiming.PropSeg + fractionalBitrateTiming.PhaseSeg1 + fractionalBitrateTiming.PhaseSeg2;
        fractionalBitrateTiming.Brp.Should().Be(36);
        fractionalQuanta.Should().Be(16);
        ((fractionalBitrateCapabilities.Clock + fractionalBitrateTiming.Brp * fractionalQuanta / 2) /
            (fractionalBitrateTiming.Brp * fractionalQuanta)).Should().Be(83_333);

        Action unsupported = () => CandleTiming.Calculate(FakeCandleApi.DefaultCapabilities, 123_457);
        unsupported.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Endpoint_Is_Registered_And_Parses_Device_And_Channel()
    {
        var prepared = CandlelightEndpoint.Prepare(CanEndpoint.Parse("candlelight://3#ch1"), null);
        ((CandlelightDeviceOptions)prepared.DeviceOptions).DeviceIndex.Should().Be(3);
        prepared.BusOptions.ChannelIndex.Should().Be(1);
        CanBus.QueryCapabilities("candlelight://0/0").Features.Should().HaveFlag(CanFeature.CanClassic);
        Action invalid = () => CandlelightEndpoint.Prepare(CanEndpoint.Parse("candlelight://bad/0"), null);
        invalid.Should().Throw<FormatException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Endpoint_Open_Wraps_Candle_Library_Load_Failures(bool wrongBitness)
    {
        Exception loadFailure = wrongBitness
            ? new BadImageFormatException("Candle.dll has the wrong bitness.")
            : new DllNotFoundException("Candle.dll");
        var api = new FakeCandleApi { ScanException = loadFailure };

        Action open = () => CandlelightEndpoint.Open(CanEndpoint.Parse("candlelight://0/0"), null,
            index => CandlelightEndpoint.ResolveDevicePath(index, api));

        var exception = open.Should().Throw<CandlelightCanException>().Which;
        exception.ErrorCode.Should().Be(CanKitErrorCode.NativeLibraryNotFound);
        exception.Operation.Should().Be("Open");
        exception.InnerException.Should().BeSameAs(loadFailure);
        exception.Message.Should().Contain("Candle.dll");
        exception.Message.Should().Contain("Candlelight USB-CAN driver");
        if (wrongBitness) exception.Message.Should().Contain("invalid or does not match");
    }

    [Fact]
    public void Endpoint_Open_Does_Not_Rewrap_Other_Failures()
    {
        var api = new FakeCandleApi();
        var endpoint = CanEndpoint.Parse("candlelight://0/0");
        Action open = () => CandlelightEndpoint.Open(endpoint, null,
            index => CandlelightEndpoint.ResolveDevicePath(index, api));
        var otherFailure = new InvalidOperationException("scan failed");
        api.ScanException = otherFailure;
        open.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(otherFailure);

        var wrapped = CandlelightCanException.NativeLibraryNotFound("Open", new DllNotFoundException("Candle.dll"));
        api.ScanException = wrapped;
        open.Should().Throw<CandlelightCanException>().Which.Should().BeSameAs(wrapped);
    }

    [Fact]
    public async Task Shared_Device_Routes_Channels_And_Closes_Only_After_Last_Lease()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        var path = Guid.NewGuid().ToString("N");
        var (device, seedLease) = CandlelightDeviceMultiplexer.Acquire(path, () => new CandlelightDevice(new CandlelightDeviceOptions(provider), api));
        using var seed = seedLease;
        using var first = (CandlelightBus)CandlelightEndpoint.Open(CanEndpoint.Parse("candlelight://0/0"), null, _ => path);
        using var second = (CandlelightBus)CandlelightEndpoint.Open(CanEndpoint.Parse("candlelight://0/1"), null, _ => path);
        api.OpenCount.Should().Be(1);
        Action duplicate = () => CandlelightEndpoint.Open(CanEndpoint.Parse("candlelight://0/0"), null, _ => path);
        duplicate.Should().Throw<InvalidOperationException>();

        api.Push(Frame(1, 0x321, 123));
        var received = await second.ReceiveAsync(1, 2000);
        received.Should().ContainSingle();
        received[0].CanFrame.ID.Should().Be(0x321);
        received[0].ReceiveTimestamp.Should().Be(TimeSpan.FromTicks(1230));
        received[0].IsEcho.Should().BeFalse();
        (await first.ReceiveAsync(1, 0)).Should().BeEmpty();

        first.Transmit(CanFrame.Classic(0x456, new byte[] { 9 })).Should().Be(1);
        api.Sent.TryDequeue(out var sent).Should().BeTrue();
        sent.CanId.Should().Be(0x456);
        sent.Channel.Should().Be(0);

        seed.Dispose();
        first.Dispose();
        api.CloseCount.Should().Be(0);
        api.Push(Frame(1, 0x322));
        (await second.ReceiveAsync(1, 2000)).Should().ContainSingle().Which.CanFrame.ID.Should().Be(0x322);
        second.Dispose();
        api.StopCount.Should().Be(2);
        api.CloseCount.Should().Be(1);
        api.FreeDeviceCount.Should().Be(1);
        Action startAfterClose = () => NewBus((CandlelightDevice)device, provider, 0);
        startAfterClose.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task Disposing_Device_Closes_Handle_And_Faults_Active_Bus()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = NewBus(device, provider, 0);
        var receive = bus.ReceiveAsync(1, -1);

        device.Dispose();
        device.Dispose();
        api.CloseCount.Should().Be(1);
        api.FreeDeviceCount.Should().Be(1);
        (await Task.WhenAny(receive, Task.Delay(3000))).Should().Be(receive);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await receive);
        Action transmit = () => bus.Transmit(CanFrame.Classic(0x123));
        transmit.Should().Throw<ObjectDisposedException>();
        bus.Dispose();
        api.StopCount.Should().Be(1);
        api.StopCountAtClose.Should().Be(1);
    }


    [Fact]
    public void Send_Rejects_A_Disposed_Bus_After_Channel_Is_Reopened()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        var oldBus = NewBus(device, provider, 0);
        oldBus.Dispose();
        using var replacementBus = NewBus(device, provider, 0);
        var frame = CandleFrameConverter.ToNative(CanFrame.Classic(0x123), 0);

        Action send = () => device.Send(0, oldBus, ref frame);
        send.Should().Throw<ObjectDisposedException>();
        api.Sent.Should().BeEmpty();
    }


    [Fact]
    public void Disposing_Device_Stops_Every_Channel_And_Closes_After_Stop_Failure()
    {
        var api = new FakeCandleApi { FailStopChannel = 0 };
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var first = NewBus(device, provider, 0);
        using var second = NewBus(device, provider, 1);

        device.Dispose();

        api.StopCount.Should().Be(2);
        api.StoppedChannels.Should().BeEquivalentTo(new byte[] { 0, 1 });
        api.StopCountAtClose.Should().Be(2);
        api.CloseCount.Should().Be(1);
        api.FreeDeviceCount.Should().Be(1);
    }

    [Fact]
    public void Independently_Created_Devices_Own_Separate_Handles()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var first = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var second = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        api.OpenCount.Should().Be(2);
        first.Dispose();
        api.CloseCount.Should().Be(1);
        second.Dispose();
        api.CloseCount.Should().Be(2);
        api.FreeDeviceCount.Should().Be(2);
    }

    [Fact]
    public void Concurrent_Leases_Share_One_Device_And_Close_Once()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        var path = Guid.NewGuid().ToString("N");
        var leases = new IDisposable[32];
        var devices = new CandlelightDevice[leases.Length];
        Parallel.For(0, leases.Length, i =>
        {
            var (device, lease) = CandlelightDeviceMultiplexer.Acquire(path, () => new CandlelightDevice(new CandlelightDeviceOptions(provider), api));
            devices[i] = (CandlelightDevice)device;
            leases[i] = lease;
        });
        foreach (var device in devices) device.Should().BeSameAs(devices[0]);
        api.OpenCount.Should().Be(1);
        Parallel.ForEach(leases, lease => { lease.Dispose(); lease.Dispose(); });
        api.CloseCount.Should().Be(1);
        api.FreeDeviceCount.Should().Be(1);
    }

    [Fact]
    public void Same_Scan_Index_With_Different_Device_Paths_Does_Not_Reuse_Device()
    {
        var provider = new CandlelightProvider();
        var api = new FakeCandleApi();
        var scanIndex = 0;
        var firstPath = $"device-{scanIndex}-first";
        var secondPath = $"device-{scanIndex}-second";
        var (firstDevice, firstLease) = CandlelightDeviceMultiplexer.Acquire(firstPath, () => new CandlelightDevice(new CandlelightDeviceOptions(provider), api));
        var (secondDevice, secondLease) = CandlelightDeviceMultiplexer.Acquire(secondPath, () => new CandlelightDevice(new CandlelightDeviceOptions(provider), api));

        firstDevice.Should().NotBeSameAs(secondDevice);
        api.OpenCount.Should().Be(2);
        firstLease.Dispose();
        secondLease.Dispose();
        api.CloseCount.Should().Be(2);
    }

    [Fact]
    public async Task Echo_Confirmations_Are_Marked_And_Normal_Mode_Suppresses_Them()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var normal = NewBus(device, provider, 0);
        using var echo = NewBus(device, provider, 1, ChannelWorkMode.Echo);
        var confirmation = Frame(0, 0x100);
        confirmation.EchoId = 0;
        api.Push(confirmation);
        confirmation.Channel = 1;
        api.Push(confirmation);
        var result = await echo.ReceiveAsync(1, 2000);
        result.Should().ContainSingle().Which.IsEcho.Should().BeTrue();
        (await normal.ReceiveAsync(1, 50)).Should().BeEmpty();
    }

    [Fact]
    public async Task Received_Frames_Use_The_Configured_Allocator()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        var allocator = new CountingAllocator();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        var options = new CandlelightBusOptions(provider) { BufferAllocator = allocator };
        using var bus = new CandlelightBus(device, options, new CandlelightTransceiver());
        api.Push(Frame(0, 0x321));
        var result = await bus.ReceiveAsync(1, 2000);
        result.Should().ContainSingle();
        allocator.Rents.Should().Be(1);
        allocator.Returns.Should().Be(0);
        result[0].CanFrame.Dispose();
        allocator.Returns.Should().Be(1);
    }

    [Fact]
    public async Task Full_Receive_Queues_Drop_Oldest_Without_Blocking_Other_Channels()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = new CandlelightBus(device, new CandlelightBusOptions(provider) { AsyncBufferCapacity = 2, AllowErrorInfo = true }, new CandlelightTransceiver());
        using var other = NewBus(device, provider, 1);
        using var firstEntered = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var lastEntered = new ManualResetEventSlim();
        using var releaseLast = new ManualResetEventSlim();
        var delivered = new ConcurrentQueue<int>();
        var fourth = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var overflow = new TaskCompletionSource<ICanErrorInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.ErrorFrameReceived += (_, info) => overflow.TrySetResult(info);
        bus.FrameReceived += (_, data) =>
        {
            var id = data.CanFrame.ID;
            delivered.Enqueue(id);
            if (id == 1) { firstEntered.Set(); releaseFirst.Wait(TimeSpan.FromSeconds(5)); }
            if (id == 4) fourth.TrySetResult(true);
            if (id == 5) { lastEntered.Set(); releaseLast.Wait(TimeSpan.FromSeconds(5)); }
        };

        try
        {
            api.Push(Frame(0, 1));
            firstEntered.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
            api.Push(Frame(0, 2));
            api.Push(Frame(0, 3));
            api.Push(Frame(0, 4));
            api.Push(Frame(1, 10));
            var otherFrames = await other.ReceiveAsync(1, 2000);
            otherFrames.Should().ContainSingle().Which.CanFrame.ID.Should().Be(10);
            otherFrames[0].CanFrame.Dispose();

            releaseFirst.Set();
            (await Task.WhenAny(fourth.Task, Task.Delay(3000))).Should().Be(fourth.Task);
            (await Task.WhenAny(overflow.Task, Task.Delay(3000))).Should().Be(overflow.Task);
            (await overflow.Task).ControllerStatus.Should().Be(CanControllerStatus.RxOverflow);
            api.Push(Frame(0, 5));
            lastEntered.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
            delivered.Should().Equal(1, 3, 4, 5);
            var received = await bus.ReceiveAsync(2, 0);
            received.Should().HaveCount(2);
            received[0].CanFrame.ID.Should().Be(3);
            received[1].CanFrame.ID.Should().Be(4);
            foreach (var item in received) item.CanFrame.Dispose();
        }
        finally
        {
            releaseFirst.Set();
            releaseLast.Set();
        }
    }

    [Fact]
    public async Task Full_Incoming_Queue_Does_Not_Lose_Fault_When_Buffer_Is_Cleared()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = new CandlelightBus(device, new CandlelightBusOptions(provider) { AsyncBufferCapacity = 1 }, new CandlelightTransceiver());
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.FrameReceived += (_, _) => { entered.Set(); release.Wait(TimeSpan.FromSeconds(5)); };
        bus.FaultOccurred += (_, error) => reported.TrySetResult(error);
        var expected = new InvalidOperationException("reader failed");

        try
        {
            bus.Enqueue(Frame(0, 1));
            entered.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
            bus.Enqueue(Frame(0, 2));
            bus.EnqueueFault(expected);
            bus.ClearBuffer();
            release.Set();
            (await Task.WhenAny(reported.Task, Task.Delay(3000))).Should().Be(reported.Task);
            (await reported.Task).Should().BeSameAs(expected);
        }
        finally { release.Set(); }
    }

    [Fact]
    public void Candlelight_Default_Receive_Capacity_Is_Bounded()
    {
        var options = new CandlelightBusOptions(new CandlelightProvider());
        options.AsyncBufferCapacity.Should().Be(1024);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    public async Task Reader_Failure_Faults_The_Bus_And_Unblocks_Receivers(int error)
    {
        var api = new FakeCandleApi { ReadError = error };
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = NewBus(device, provider, 0);
        var fault = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.FaultOccurred += (_, exception) => fault.TrySetResult(exception);
        var receive = bus.ReceiveAsync(1, -1);
        api.FailRead = true;
        (await Task.WhenAny(fault.Task, Task.Delay(3000))).Should().Be(fault.Task);
        (await fault.Task).Message.Should().Contain($"read frame (error {error})");
        (await Task.WhenAny(receive, Task.Delay(3000))).Should().Be(receive);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await receive);
        Action transmit = () => bus.Transmit(CanFrame.Classic(0x123));
        transmit.Should().Throw<InvalidOperationException>().WithMessage("*reader has stopped*");
    }

    [Fact]
    public async Task Disposing_Bus_Unblocks_A_Pending_Receiver()
    {
        var api = new FakeCandleApi();
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        using var bus = NewBus(device, provider, 0);
        var receive = bus.ReceiveAsync(1, -1);
        bus.Dispose();
        (await Task.WhenAny(receive, Task.Delay(3000))).Should().Be(receive);
        (await receive).Should().BeEmpty();
    }

    [Fact]
    public void Disposing_Bus_Swallows_Channel_Stop_Failure()
    {
        var api = new FakeCandleApi { FailStopChannel = 0 };
        var provider = new CandlelightProvider();
        using var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), api);
        var bus = NewBus(device, provider, 0);

        Action dispose = bus.Dispose;

        dispose.Should().NotThrow();
        api.StopCount.Should().Be(1);
        bus.Dispose();
        api.StopCount.Should().Be(1);
    }

    [Fact]
    public void Failed_Open_And_Channel_Start_Release_Native_Resources()
    {
        var provider = new CandlelightProvider();
        var openApi = new FakeCandleApi { FailOpen = true };
        Action open = () => new CandlelightDevice(new CandlelightDeviceOptions(provider), openApi);
        open.Should().Throw<InvalidOperationException>();
        openApi.FreeListCount.Should().Be(1);
        openApi.FreeDeviceCount.Should().Be(1);
        openApi.CloseCount.Should().Be(0);

        var startApi = new FakeCandleApi { FailStart = true };
        using (var device = new CandlelightDevice(new CandlelightDeviceOptions(provider), startApi))
        {
            Action start = () => NewBus(device, provider, 0);
            start.Should().Throw<InvalidOperationException>();
        }
        startApi.StopCount.Should().Be(0);
        startApi.CloseCount.Should().Be(1);
        startApi.FreeDeviceCount.Should().Be(1);
    }

    private static CandlelightBus NewBus(CandlelightDevice device, CandlelightProvider provider, int channel, ChannelWorkMode mode = ChannelWorkMode.Normal)
    {
        var options = new CandlelightBusOptions(provider) { ChannelIndex = channel, WorkMode = mode };
        return new CandlelightBus(device, options, new CandlelightTransceiver());
    }

    private static CandleNative.Frame Frame(byte channel, uint id, uint timestamp = 0) => new()
    {
        EchoId = uint.MaxValue,
        CanId = id,
        Channel = channel,
        Dlc = 1,
        Data = new byte[] { 42, 0, 0, 0, 0, 0, 0, 0 },
        TimestampMicroseconds = timestamp
    };

    private sealed class CountingAllocator : IBufferAllocator
    {
        public int Rents { get; private set; }
        public int Returns { get; private set; }
        public bool FrameNeedDispose => true;
        public IMemoryOwner<byte> Rent(int length, bool zeroFill = false)
        {
            Rents++;
            return new Owner(this, length);
        }

        private sealed class Owner(CountingAllocator allocator, int length) : IMemoryOwner<byte>
        {
            public Memory<byte> Memory { get; } = new byte[length];
            public void Dispose() => allocator.Returns++;
        }
    }

    private sealed class FakeCandleApi : ICandleApi
    {
        internal static CandleNative.Capabilities DefaultCapabilities => new()
        {
            Feature = 0x1019, Clock = 16_000_000, Tseg1Min = 1, Tseg1Max = 16,
            Tseg2Min = 1, Tseg2Max = 8, SjwMax = 4, BrpMin = 1, BrpMax = 1024, BrpIncrement = 1
        };
        private readonly ConcurrentQueue<CandleNative.Frame> _frames = new();
        private int _error = (int)CandleNative.Errors.ReadTimeout;
        public readonly ConcurrentQueue<CandleNative.Frame> Sent = new();
        public bool FailOpen { get; set; }
        public Exception? ScanException { get; set; }
        public bool FailStart { get; set; }
        public byte? FailStopChannel { get; set; }
        public volatile bool FailRead;
        public int ReadError { get; set; } = 17;
        public Action? OnRead { get; set; }
        public Action? OnLastError { get; set; }
        public int OpenCount { get; private set; }
        public int CloseCount { get; private set; }
        public int FreeDeviceCount { get; private set; }
        public int FreeListCount { get; private set; }
        public int StopCount { get; private set; }
        public uint LastReadTimeoutMilliseconds { get; private set; }
        public int StopCountAtClose { get; private set; }
        public readonly ConcurrentQueue<byte> StoppedChannels = new();
        public void Push(CandleNative.Frame frame) => _frames.Enqueue(frame);
        public bool Scan(out IntPtr list)
        {
            if (ScanException != null) throw ScanException;
            list = (IntPtr)1;
            return true;
        }
        public bool FreeList(IntPtr list) { FreeListCount++; return true; }
        public bool ListLength(IntPtr list, out byte length) { length = 1; return true; }
        public bool GetDevice(IntPtr list, byte index, out IntPtr device) { device = (IntPtr)2; return true; }
        public string? GetPath(IntPtr device) => "fake-device-path";
        public bool Open(IntPtr device) { OpenCount++; if (FailOpen) _error = 17; return !FailOpen; }
        public bool Close(IntPtr device) { StopCountAtClose = StopCount; CloseCount++; return true; }
        public bool FreeDevice(IntPtr device) { FreeDeviceCount++; return true; }
        public bool ChannelCount(IntPtr device, out byte count) { count = 2; return true; }
        public CandleNative.Capabilities ChannelCapabilities { get; set; } = DefaultCapabilities;
        public bool GetCapabilities(IntPtr device, byte channel, out CandleNative.Capabilities capabilities) { capabilities = ChannelCapabilities; return true; }
        public bool SetTiming(IntPtr device, byte channel, ref CandleNative.BitTiming timing) => true;
        public bool Start(IntPtr device, byte channel, CandleNative.Mode mode) { if (FailStart) _error = 17; return !FailStart; }
        public bool Stop(IntPtr device, byte channel)
        {
            StopCount++;
            StoppedChannels.Enqueue(channel);
            if (FailStopChannel == channel) _error = 17;
            return FailStopChannel != channel;
        }
        public bool Send(IntPtr device, byte channel, ref CandleNative.Frame frame) { Sent.Enqueue(frame); return true; }
        public bool Read(IntPtr device, out CandleNative.Frame frame, uint timeoutMilliseconds)
        {
            LastReadTimeoutMilliseconds = timeoutMilliseconds;
            OnRead?.Invoke();
            if (FailRead) { frame = default; _error = ReadError; return false; }
            if (_frames.TryDequeue(out frame)) return true;
            Thread.Sleep((int)timeoutMilliseconds);
            _error = (int)CandleNative.Errors.ReadTimeout;
            return false;
        }
        public void SetError(int error) => _error = error;
        public int LastError(IntPtr device)
        {
            OnLastError?.Invoke();
            return _error;
        }
    }
}
