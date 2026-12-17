#if !FAKE
using System.Runtime.InteropServices;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core.Exceptions;

namespace CanKit.Adapter.Ixxat.Native;

internal sealed class VciChannel : IDisposable
{
    private const uint Timeout = 0xE001000B, NoMoreItems = 0xE001000F, AlreadyInitialized = 0xE0010011;
    private const uint RxEmpty = 0xE0010012, TxFull = 0xE0010013;
    private const ushort FifoSize = 1024;
    private const byte PassAll = 2;
    private static readonly object InitGate = new();
    private static bool _classicReady, _fdReady;
    private readonly bool _fd;
    private nint _device, _channel, _control;
    private bool _started;

    public nint Handle => _channel;
    public double TicksPerUnit { get; private set; }

    private static void Check(uint status, string operation)
    {
        if (status != 0) throw new IxxatException(operation, status);
    }

    private static void Initialize(bool fd)
    {
        lock (InitGate)
        {
            if (fd ? _fdReady : _classicReady) return;
            uint result = fd ? FdApi.vciInitialize() : ClassicApi.vciInitialize();
            if (result != AlreadyInitialized) Check(result, "vciInitialize");
            if (fd) _fdReady = true;
            else _classicReady = true;
        }
    }

    private static IEnumerable<VciDeviceInfo> Devices(bool fd)
    {
        Initialize(fd);
        Check(fd ? FdApi.vciEnumDeviceOpen(out var iterator) : ClassicApi.vciEnumDeviceOpen(out iterator),
            "vciEnumDeviceOpen");
        try
        {
            while (true)
            {
                var status = fd ? FdApi.vciEnumDeviceNext(iterator, out var info)
                    : ClassicApi.vciEnumDeviceNext(iterator, out info);
                if (status == NoMoreItems) yield break;
                Check(status, "vciEnumDeviceNext");
                yield return info;
            }
        }
        finally
        {
            if (fd) FdApi.vciEnumDeviceClose(iterator);
            else ClassicApi.vciEnumDeviceClose(iterator);
        }
    }

    public static IEnumerable<(int Device, int Channel, string Name)> Discover()
    {
        var endpoints = new List<(int, int, string)>();
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return endpoints;
        try
        {
            int index = 0;
            foreach (var info in Devices(false))
            {
                int deviceIndex = index++;
                long id = info.ObjectId;
                if (ClassicApi.vciDeviceOpen(ref id, out var device) != 0) continue;
                try
                {
                    if (ClassicApi.vciDeviceGetCaps(device, out var caps) != 0) continue;
                    int count = caps.CanCount();
                    for (int i = 0; i < count; ++i)
                        endpoints.Add((deviceIndex, i, info.Name));
                }
                finally { ClassicApi.vciDeviceClose(device); }
            }
        }
        catch (Exception ex) when (NativeLibraryLoad.IsFailure(ex) || ex is IxxatException or EntryPointNotFoundException)
        {
            // Discovery is best effort. Opening a channel surfaces the driver error.
        }
        return endpoints;
    }

    public VciChannel(IxxatBusOptions options, VciTiming timing)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException("Ixxat VCI V4 requires Windows.");

        _fd = timing.IsFd;
        try
        {
            var info = Devices(_fd).Skip(options.DeviceIndex).Select(d => (VciDeviceInfo?)d).FirstOrDefault()
                ?? throw new CanBusCreationException($"Ixxat device {options.DeviceIndex} was not found.");
            long id = info.ObjectId;
            uint index = (uint)options.ChannelIndex;
            Check(_fd ? FdApi.vciDeviceOpen(ref id, out var device) : ClassicApi.vciDeviceOpen(ref id, out device),
                "vciDeviceOpen");
            _device = device;
            Check(_fd ? FdApi.canChannelOpen(device, index, 0, out var channel)
                : ClassicApi.canChannelOpen(device, index, 0, out channel), "canChannelOpen");
            _channel = channel;
            Check(_fd ? FdApi.canChannelInitialize(channel, FifoSize, 1, FifoSize, 1, 0, PassAll)
                : ClassicApi.canChannelInitialize(channel, FifoSize, 1, FifoSize, 1), "canChannelInitialize");
            Check(_fd ? FdApi.canChannelActivate(channel, 1)
                : ClassicApi.canChannelActivate(channel, 1), "canChannelActivate");
            Check(_fd ? FdApi.canControlOpen(device, index, out var control)
                : ClassicApi.canControlOpen(device, index, out control), "canControlOpen");
            _control = control;
            Configure(options, timing);
            Start(1);
        }
        catch (Exception ex)
        {
            Dispose();
            if (NativeLibraryLoad.IsFailure(ex))
                throw new IxxatException(_fd ? FdApi.Library : ClassicApi.Library, ex);
            throw;
        }
    }

    private void Configure(IxxatBusOptions options, VciTiming timing)
    {
        uint features, clock, divisor;
        if (_fd)
        {
            Check(FdApi.canControlGetCaps(_control, out var caps), "canControlGetCaps");
            (features, clock, divisor) = (caps.Features, caps.Clock, caps.Divisor);
            if ((features & 0x6000) != 0x6000)
                throw new CanBusConfigurationException("Ixxat controller lacks CAN FD or fast data support.");
        }
        else
        {
            Check(ClassicApi.canControlGetCaps(_control, out var caps), "canControlGetCaps");
            (features, clock, divisor) = (caps.Features, caps.Clock, caps.Divisor);
        }

        if (clock == 0 || divisor == 0)
            throw new CanBusConfigurationException("VCI reported an invalid timestamp clock.");
        TicksPerUnit = TimeSpan.TicksPerSecond * (double)divisor / clock;
        byte mode = 3; // standard and extended identifiers
        if (options.WorkMode == ChannelWorkMode.ListenOnly)
        {
            if ((features & 0x40) == 0)
                throw new CanBusConfigurationException("Ixxat controller lacks listen-only support.");
            mode |= 8;
        }
        if (options.AllowErrorInfo)
        {
            if ((features & 8) == 0)
                throw new CanBusConfigurationException("Ixxat controller lacks error frame support.");
            mode |= 4;
        }

        if (_fd)
        {
            var nominal = timing.Nominal;
            var data = timing.Data;
            Check(FdApi.canControlInitialize(_control, mode, 3, PassAll, PassAll, 0, 0,
                ref nominal, ref data), "canControlInitialize");
        }
        else
        {
            Check(ClassicApi.canControlInitialize(_control, mode, timing.Btr0, timing.Btr1), "canControlInitialize");
            Check(ClassicApi.canControlSetAccFilter(_control, 0, 0, 0), "canControlSetAccFilter");
            Check(ClassicApi.canControlSetAccFilter(_control, 1, 0, 0), "canControlSetAccFilter");
        }
    }

    public bool TryWrite(VciMessage msg, uint timeout)
    {
        uint status;
        if (_fd) status = FdApi.canChannelSendMessage(_channel, timeout, ref msg);
        else
        {
            var classic = ClassicMessage.From(msg);
            status = ClassicApi.canChannelSendMessage(_channel, timeout, ref classic);
        }
        if (status is Timeout or TxFull) return false;
        Check(status, "canChannelSendMessage");
        return true;
    }

    public bool TryRead(out VciMessage msg) => Read(20, out msg);

    private bool Read(uint timeout, out VciMessage msg)
    {
        uint status;
        if (_fd) status = FdApi.canChannelReadMessage(_channel, timeout, out msg);
        else
        {
            status = ClassicApi.canChannelReadMessage(_channel, timeout, out var classic);
            msg = status == 0 ? classic.ToMessage() : default;
        }
        if (status is Timeout or RxEmpty) return false;
        Check(status, "canChannelReadMessage");
        return true;
    }

    public void Clear(Action<VciMessage> onDiscard)
    {
        // A live bus may never become idle. Drain at most one FIFO.
        for (int i = 0; i < FifoSize && Read(0, out var message); i++)
            onDiscard(message);
    }

    private void Start(int enabled)
    {
        Check(_fd ? FdApi.canControlStart(_control, enabled)
            : ClassicApi.canControlStart(_control, enabled), "canControlStart");
        _started = enabled != 0;
    }

    public void Reset(Action<VciMessage> onDiscard)
    {
        Start(0);
        try { Clear(onDiscard); }
        finally { Start(1); }
    }

    public void Dispose()
    {
        if (_fd)
        {
            if (_started) FdApi.canControlStart(_control, 0);
            if (_control != 0) FdApi.canControlClose(_control);
            if (_channel != 0) FdApi.canChannelClose(_channel);
            if (_device != 0) FdApi.vciDeviceClose(_device);
        }
        else
        {
            if (_started) ClassicApi.canControlStart(_control, 0);
            if (_control != 0) ClassicApi.canControlClose(_control);
            if (_channel != 0) ClassicApi.canChannelClose(_channel);
            if (_device != 0) ClassicApi.vciDeviceClose(_device);
        }
        _started = false;
        _control = _channel = _device = 0;
    }
}
#endif
