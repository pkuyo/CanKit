using System;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Adapter.ZLG.Diagnostics;
using CanKit.Adapter.ZLG.Native;
using CanKit.Core.Definitions;
using CanKit.Core.Exceptions;

namespace CanKit.Adapter.ZLG.Utils;

public sealed class ZlgPeriodicTx : IPeriodicTx
{
    private readonly ZlgCanBus _bus;
    private readonly object _evtGate = new();
    private CanFrame _frame;
    private ushort _index;
    private volatile int _remaining;
    private bool _stopped;

    public ZlgPeriodicTx(ZlgCanBus bus, CanFrame frame, PeriodicTxOptions options)
    {
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));


        if (options.Repeat >= 0)
        {
            throw new CanBusConfigurationException(
                "ZLG periodic transmit does not support finite Repeat values; use Repeat = -1.");
        }

        // Validate frame type vs channel. A CAN FD channel also sends classic frames (auto_send).
        if (frame.FrameKind is CanFrameType.Can20 &&
            bus.Options.ProtocolMode is not (CanProtocolMode.Can20 or CanProtocolMode.CanFd))
            throw new CanFeatureNotSupportedException(CanFeature.CanClassic, bus.Options.Features);
        if (frame.FrameKind is CanFrameType.CanFd && bus.Options.ProtocolMode is not CanProtocolMode.CanFd)
            throw new CanFeatureNotSupportedException(CanFeature.CanFd, bus.Options.Features);

        _frame = frame;
        Period = options.Period <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : options.Period;
        RepeatCount = options.Repeat;
        _remaining = options.Repeat;

        // Creation runs under the bus's periodic gate and registers the transmit with the bus,
        // whether it comes from ZlgCanBus.TransmitPeriodic or from this public constructor.
        // Otherwise Update, Stop and the cleanup in ZlgCanBus.Dispose would not know about it.
        lock (bus.PeriodicGate)
        {
            // Unique index (best effort, ushort range)
            _index = (ushort)bus.GetAutoSendIndex();
            try
            {
                // Fire once immediately if requested
                if (options.FireImmediately)
                {
                    try
                    {
                        _ = _bus.Transmit(new[] { frame }.AsSpan(), 0);
                    }
                    catch { }
                }

                // Program device auto transmit; repeat is managed by software monitor if finite
                ApplyHardware(true, _frame, Period);
                bus.RegisterPeriodicWhileLocked(this);
            }
            catch
            {
                // A constructor that throws is never Disposed by the caller: return the
                // auto-send slot already taken so failed attempts cannot exhaust the pool.
                try { _bus.FreeAutoSendIndex(_index); } catch { /* ignored */ }
                throw;
            }
        }
    }

    public TimeSpan Period { get; private set; }
    public int RepeatCount { get; private set; }
    public int RemainingCount { get; } = -1;
    internal ushort Index => _index;

    public void Stop() => _bus.StopPeriodic(this);

    public void Update(CanFrame? frame = null, TimeSpan? period = null, int? repeatCount = null)
        => _bus.UpdatePeriodic(this, frame, period, repeatCount);

    internal void UpdateWhileLocked(CanFrame? frame, TimeSpan? period, int? repeatCount)
    {
        if (_stopped) throw new CanBusDisposedException();

        // Validate frame type vs channel. A CAN FD channel also sends classic frames (auto_send).
        if (frame?.FrameKind is CanFrameType.Can20 &&
            _bus.Options.ProtocolMode is not (CanProtocolMode.Can20 or CanProtocolMode.CanFd))
            throw new CanFeatureNotSupportedException(CanFeature.CanClassic, _bus.Options.Features);
        if (frame?.FrameKind is CanFrameType.CanFd && _bus.Options.ProtocolMode is not CanProtocolMode.CanFd)
            throw new CanFeatureNotSupportedException(CanFeature.CanFd, _bus.Options.Features);

        if (frame is not null) _frame = frame.Value;

        if (period is not null) Period = period.Value <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : period.Value;
        if (repeatCount is not null)
        {
            RepeatCount = repeatCount.Value;
            _remaining = repeatCount.Value;
        }

        ApplyHardware(true, _frame, Period);
    }

    public void Dispose()
    {
        Stop();
    }

    internal void StopWhileLocked(bool stopHardware)
    {
        if (_stopped) return;
        _stopped = true;
        if (!stopHardware) return;
        try
        {
            StopHardware();
        }
        catch
        {
            // Bus shutdown must continue even when a device rejects cleanup.
        }
    }

    /// <inheritdoc />
    public event EventHandler<Exception>? Faulted
    {
        // Native scheduling has no software transmit worker to report faults.
        add { }
        remove { }
    }

    public event EventHandler? Completed
    {
        add
        {
            throw new CanKitException(
                CanKitErrorCode.FeatureNotSupported,
                "ZLG periodic transmit does not support Completed event notifications.");
        }
        remove
        {
            throw new CanKitException(
                CanKitErrorCode.FeatureNotSupported,
                "ZLG periodic transmit does not support Completed event notifications.");
        }
    }

    private void StopHardware()
    {
        // Disable only this auto-send entry (by index) instead of clearing all
        // entries on the channel, then apply the change.
        ApplyHardware(false, _frame, Period);
    }

    private unsafe void ApplyHardware(bool enable, CanFrame frame, TimeSpan period)
    {
        var interval = (uint)Math.Max(1, (int)Math.Round(period.TotalMilliseconds));
        var chan = _bus.Options.ChannelIndex;

        if (frame.FrameKind is CanFrameType.Can20)
        {
            var obj = new ZLGCAN.ZCAN_AUTO_TRANSMIT_OBJ
            {
                enable = (ushort)(enable ? 1 : 0),
                index = _index,
                interval = interval,
                obj = frame.ToTransmitData(_bus.Options.TxRetryPolicy, _bus.Options.WorkMode == ChannelWorkMode.Echo)
            };

            var path = $"{chan}/auto_send";
            var ret = ZLGCAN.ZCAN_SetValue(_bus.Handle.DeviceHandle, path, (IntPtr)(&obj));
            ZlgErr.ThrowIfError(ret, "ZCAN_SetValue(auto_send)", _bus.Handle);
        }
        else if (frame.FrameKind is CanFrameType.CanFd)
        {
            var obj = new ZLGCAN.ZCANFD_AUTO_TRANSMIT_OBJ
            {
                enable = (ushort)(enable ? 1 : 0),
                index = _index,
                interval = interval,
                obj = frame.ToTransmitFdData(_bus.Options.TxRetryPolicy, _bus.Options.WorkMode == ChannelWorkMode.Echo)
            };

            var path = $"{chan}/auto_send_canfd";
            var ret = ZLGCAN.ZCAN_SetValue(_bus.Handle.DeviceHandle, path, (IntPtr)(&obj));
            ZlgErr.ThrowIfError(ret, "ZCAN_SetValue(auto_send_canfd)", _bus.Handle);
        }
        else
        {
            throw new NotSupportedException("Unsupported frame type for ZLG periodic transmit.");
        }

        if (!_bus.AutoSendAppliesImmediately)
        {
            ZlgErr.ThrowIfError(ZLGCAN.ZCAN_SetValue(_bus.Handle.DeviceHandle, $"{chan}/apply_auto_send", "0"),
                "ZCAN_SetValue(apply_auto_send)", _bus.Handle);
        }
    }
}
