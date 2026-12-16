using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core.Exceptions;
using CanKit.Adapter.Candlelight.Native;

namespace CanKit.Adapter.Candlelight;

public sealed class CandlelightDevice : ICanDevice<CandlelightDeviceRtConfigurator>
{
    private const uint ReadTimeoutMilliseconds = 2;
    private readonly object _gate = new();
    private readonly object _sendGate = new();
    private readonly Dictionary<byte, CandlelightBus> _channels = new();
    private readonly IntPtr _handle;
    private readonly ICandleApi _api;
    private readonly Thread _reader;
    private bool _stopping;
    private Exception? _fault;

    internal CandlelightDevice(CandlelightDeviceOptions options) : this(options, CandleApi.Instance) { }

    internal CandlelightDevice(CandlelightDeviceOptions options, ICandleApi api)
    {
        Options = new CandlelightDeviceRtConfigurator();
        Options.Init(options);
        var index = options.DeviceIndex;
        if (ReferenceEquals(api, CandleApi.Instance) && !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException("Candle.dll is supported only on Windows.");
        if (index > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(options.DeviceIndex));
        _api = api;
        IntPtr list = IntPtr.Zero;
        IntPtr device = IntPtr.Zero;
        var opened = false;
        try
        {
            if (!api.Scan(out list))
                throw new InvalidOperationException("Candle device scan failed.");
            if (!api.ListLength(list, out var count))
                throw new InvalidOperationException("Could not retrieve Candle device list length.");
            if (options.DevicePath == null && index >= count)
                throw new InvalidOperationException($"Candle device index {index} is not available.");
            if (options.DevicePath == null)
            {
                if (!api.GetDevice(list, (byte)index, out device))
                    throw new InvalidOperationException($"Could not retrieve Candle device {index}.");
            }
            else
            {
                for (byte candidateIndex = 0; candidateIndex < count; candidateIndex++)
                {
                    if (!api.GetDevice(list, candidateIndex, out var candidate)) continue;
                    var matched = false;
                    try
                    {
                        matched = string.Equals(api.GetPath(candidate), options.DevicePath, StringComparison.Ordinal);
                        if (matched) device = candidate;
                    }
                    finally
                    {
                        if (!matched) api.FreeDevice(candidate);
                    }
                    if (matched) break;
                }
                if (device == IntPtr.Zero)
                    throw new InvalidOperationException($"Candle device path '{options.DevicePath}' is not available.");
            }
            if (!api.Open(device))
                throw Error(api, device, "open device");
            opened = true;
            _handle = device;
        }
        catch (Exception ex) when (NativeLibraryLoad.IsFailure(ex))
        {
            if (opened) api.Close(device);
            if (device != IntPtr.Zero) api.FreeDevice(device);
            throw CandlelightCanException.NativeLibraryNotFound("Open", ex);
        }
        catch
        {
            if (opened) api.Close(device);
            if (device != IntPtr.Zero) api.FreeDevice(device);
            throw;
        }
        finally
        {
            if (list != IntPtr.Zero) api.FreeList(list);
        }
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"Candlelight {index}" };
        try { _reader.Start(); }
        catch
        {
            try { api.Close(_handle); }
            finally { api.FreeDevice(_handle); }
            throw;
        }
    }

    public CandlelightDeviceRtConfigurator Options { get; }
    IDeviceRTOptionsConfigurator ICanDevice.Options => Options;
    public void ApplyConfig(ICanOptions options) => throw new NotSupportedException("Candlelight device options cannot be changed after opening.");

    public void Dispose()
    {
        CandlelightBus[] channels;
        byte[] channelIds;
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            channels = new CandlelightBus[_channels.Count];
            channelIds = new byte[_channels.Count];
            var index = 0;
            foreach (var channel in _channels)
            {
                channels[index] = channel.Value;
                channelIds[index] = channel.Key;
                index++;
            }
            _channels.Clear();
            Monitor.PulseAll(_gate);
        }
        foreach (var channel in channels) channel.EnqueueFault(new ObjectDisposedException(nameof(CandlelightDevice)));
        _reader.Join();
        lock (_sendGate)
        {
            foreach (var channel in channelIds)
            {
                try { _api.Stop(_handle, channel); }
                catch { }
            }
            try { _api.Close(_handle); }
            finally { _api.FreeDevice(_handle); }
        }
    }

    internal IntPtr Handle => _handle;

    internal void Start(byte channel, CandlelightBus bus, CandlelightBusOptions options)
    {
        lock (_sendGate)
        {
            lock (_gate)
            {
                ThrowIfUnavailable();
                if (_channels.ContainsKey(channel))
                    throw new InvalidOperationException($"Candle channel {channel} is already open.");
                if (!_api.ChannelCount(_handle, out var count))
                    throw Error(_api, _handle, "query channel count");
                if (channel >= count)
                    throw new ArgumentOutOfRangeException(nameof(channel));
                if (!_api.GetCapabilities(_handle, channel, out var caps))
                    throw Error(_api, _handle, "query channel capabilities");
                var nominal = options.BitTiming.Classic?.Nominal ?? throw new ArgumentException("Classic CAN timing is required.");
                var clockMHz = options.BitTiming.Classic?.clockMHz;
                if (clockMHz.HasValue && (ulong)clockMHz.Value * 1_000_000 != caps.Clock)
                    throw new ArgumentException("The configured CAN clock does not match the device clock.");
                if (nominal.Segments is { } configured &&
                    (configured.Tseg1 < caps.Tseg1Min || configured.Tseg1 > caps.Tseg1Max ||
                     configured.Tseg2 < caps.Tseg2Min || configured.Tseg2 > caps.Tseg2Max ||
                     configured.Sjw == 0 || configured.Sjw > caps.SjwMax || configured.Sjw > configured.Tseg2 ||
                     configured.Brp < caps.BrpMin || configured.Brp > caps.BrpMax ||
                     caps.BrpIncrement == 0 || configured.Brp % caps.BrpIncrement != 0))
                    throw new ArgumentException("The configured bit timing is outside the device capabilities.");
                var timing = nominal.Segments is { } segments
                    ? new CandleNative.BitTiming { PropSeg = segments.Tseg1 / 2, PhaseSeg1 = segments.Tseg1 - segments.Tseg1 / 2, PhaseSeg2 = segments.Tseg2, Sjw = segments.Sjw, Brp = segments.Brp }
                    : CandleTiming.Calculate(caps, nominal.Bitrate ?? throw new ArgumentException("A CAN bitrate is required."), nominal.SamplePointPermille ?? 875);
                var mode = CandleNative.Mode.Normal;
                if (options.WorkMode == ChannelWorkMode.ListenOnly)
                    mode |= CandleNative.Mode.ListenOnly;
                if (options.TxRetryPolicy == TxRetryPolicy.NoRetry)
                    mode |= CandleNative.Mode.OneShot;
                if (options.AllowErrorInfo)
                    mode |= CandleNative.Mode.BusErrorReporting;
                var availableFeatures = CanFeature.CanClassic | CanFeature.Echo |
                    ((caps.Feature & (uint)CandleNative.Mode.ListenOnly) != 0 ? CanFeature.ListenOnly : 0) |
                    ((caps.Feature & (uint)CandleNative.Mode.OneShot) != 0 ? CanFeature.TxRetryPolicy : 0) |
                    ((caps.Feature & (uint)CandleNative.Mode.BusErrorReporting) != 0 ? CanFeature.ErrorFrame : 0);
                if (options.WorkMode == ChannelWorkMode.ListenOnly && (availableFeatures & CanFeature.ListenOnly) == 0)
                    throw new CanFeatureNotSupportedException(CanFeature.ListenOnly, availableFeatures);
                if (options.TxRetryPolicy == TxRetryPolicy.NoRetry && (availableFeatures & CanFeature.TxRetryPolicy) == 0)
                    throw new CanFeatureNotSupportedException(CanFeature.TxRetryPolicy, availableFeatures);
                if (options.AllowErrorInfo && (availableFeatures & CanFeature.ErrorFrame) == 0)
                    throw new CanFeatureNotSupportedException(CanFeature.ErrorFrame, availableFeatures);
                if ((caps.Feature & (uint)CandleNative.Mode.HardwareTimestamp) != 0)
                    mode |= CandleNative.Mode.HardwareTimestamp;
                if (!_api.SetTiming(_handle, channel, ref timing))
                    throw Error(_api, _handle, "set bit timing");
                if (!_api.Start(_handle, channel, mode))
                    throw Error(_api, _handle, "start channel");
                _channels.Add(channel, bus);
                Monitor.PulseAll(_gate);
                options.Features = availableFeatures;
                options.Capabilities = new Capability(options.Features);
            }
        }
    }

    internal void Stop(byte channel, CandlelightBus bus)
    {
        lock (_sendGate)
        {
            lock (_gate)
            {
                if (_channels.TryGetValue(channel, out var current) && ReferenceEquals(current, bus))
                {
                    _channels.Remove(channel);
                    if (!_api.Stop(_handle, channel))
                        throw Error(_api, _handle, "stop channel");
                }
            }
        }
    }

    internal void Send(byte channel, CandlelightBus bus, ref CandleNative.Frame frame)
    {
        lock (_sendGate)
        {
            lock (_gate)
            {
                ThrowIfUnavailable();
                if (!_channels.TryGetValue(channel, out var current) || !ReferenceEquals(current, bus))
                    throw new ObjectDisposedException(nameof(CandlelightBus));
            }
            if (!_api.Send(_handle, channel, ref frame))
                throw Error(_api, _handle, "send frame");
        }
    }

    private void ReadLoop()
    {
        try
        {
            while (true)
            {
                CandlelightBus? destination = null;
                lock (_gate)
                {
                    while (!_stopping && _channels.Count == 0) Monitor.Wait(_gate);
                    if (_stopping) return;
                }
                var received = _api.Read(_handle, out var frame, ReadTimeoutMilliseconds);
                if (received)
                {
                    lock (_gate)
                        _channels.TryGetValue(frame.Channel, out destination);
                }
                else
                {
                    var error = _api.LastError(_handle);
                    // Other operations can overwrite the device's last-error state.
                    if (error == (int)CandleNative.Errors.ReadPrepare || error == (int)CandleNative.Errors.ReadWait ||
                        error == (int)CandleNative.Errors.ReadResult || error == (int)CandleNative.Errors.ReadSize)
                        throw Error("read frame", error);
                }
                destination?.Enqueue(frame);
            }
        }
        catch (Exception ex)
        {
            CandlelightBus[] channels;
            lock (_gate)
            {
                _fault = ex;
                channels = new CandlelightBus[_channels.Count];
                _channels.Values.CopyTo(channels, 0);
            }
            foreach (var channel in channels) channel.EnqueueFault(ex);
        }
    }

    private void ThrowIfUnavailable()
    {
        if (_stopping) throw new ObjectDisposedException(nameof(CandlelightDevice));
        if (_fault != null) throw new InvalidOperationException("The Candle device reader has stopped.", _fault);
    }

    private static Exception Error(ICandleApi api, IntPtr device, string operation) =>
        Error(operation, api.LastError(device));

    private static Exception Error(string operation, int error) =>
        new InvalidOperationException($"Candle failed to {operation} (error {error}).");
}
