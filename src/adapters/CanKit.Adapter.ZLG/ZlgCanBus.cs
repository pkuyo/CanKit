using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI;
using CanKit.Abstractions.SPI.Common;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Adapter.ZLG.Definitions;
using CanKit.Adapter.ZLG.Diagnostics;
using CanKit.Adapter.ZLG.Exceptions;
using CanKit.Adapter.ZLG.Native;
using CanKit.Adapter.ZLG.Options;
using CanKit.Adapter.ZLG.Transceivers;
using CanKit.Adapter.ZLG.Utils;
using CanKit.Core.Definitions;
using CanKit.Core.Diagnostics;
using CanKit.Core.Exceptions;
using CanKit.Core.Utils;

namespace CanKit.Adapter.ZLG
{

    public sealed class ZlgCanBus : ICanBus<ZlgBusRtConfigurator>, IOwnership
    {
        private readonly HashSet<int> _autoSendIndexes = new();
        private readonly HashSet<ZlgPeriodicTx> _periodicTransmits = new();
        private readonly ChannelSlot _channel;
        private readonly bool _registered;
        private int _disposeEntered;
        private readonly object _autoSendGate = new();

        private readonly IntPtr _devicePtr;

        private readonly object _evtGate = new();

        private readonly ZlgChannelHandle _handle;

        private readonly ITransceiver _transceiver;

        private EventHandler<ICanErrorInfo>? _errorOccurred;

        private EventHandler<CanReceiveData>? _frameReceived;

        private EventHandler<CanReceiveDataView>? _frameObserved;

        private bool _isDisposed;

        private bool _txRejectLogged;

        private IDisposable? _owner;

        private CancellationTokenSource? _pollCts;

        private Task? _pollTask;
        private Func<CanFrame, bool>? _softwareFilterPredicate;
        private bool _useSoftwareFilter;
        private readonly AsyncFramePipe<CanReceiveData> _asyncRx;
        private readonly ZlgDeviceKind _deviceType;
        private readonly CanExceptionPolicy _exceptionPolicy;
        private readonly CanBusExceptionDispatcher _exceptions;
        internal ZlgCanBus(ZlgCanDevice device, IBusOptions options, ITransceiver transceiver, ICanModelProvider provider)
        {
            ZlgPlatformGuard.EnsureSupported();
            _devicePtr = device.NativeHandler.DangerousGetHandle();
            _deviceType = (ZlgDeviceKind)((ZlgDeviceType)device.Options.DeviceType).Code;

            Options = new ZlgBusRtConfigurator();
            Options.Init((ZlgBusOptions)options);
            _asyncRx = new AsyncFramePipe<CanReceiveData>(Options.AsyncBufferCapacity > 0 ? Options.AsyncBufferCapacity : null,
                static data => data.CanFrame.Dispose());
            _exceptionPolicy = options.ExceptionPolicy ?? CanExceptionPolicy.Default;
            _exceptions = new CanBusExceptionDispatcher(
                "ZLG CAN bus",
                _exceptionPolicy,
                raiseBackground: ex =>
                {
                    try { var snap = Volatile.Read(ref BackgroundExceptionOccurred); snap?.Invoke(this, ex); } catch { /*ignore*/ }
                },
                raiseFault: ex =>
                {
                    _asyncRx.Complete(ex);
                    try { var snap = Volatile.Read(ref FaultOccurred); snap?.Invoke(this, ex); } catch { /*ignore*/ }
                },
                stopBackground: () =>
                {
                    try { StopReceiveLoop(); } catch { /*ignore*/ }
                },
                failAsyncReceivers: ex =>
                {
                    try { _asyncRx.ExceptionOccured(ex); } catch { /*ignore*/ }
                });
            CanKitLogger.LogInformation($"ZLG: Initializing channel '{Options.ChannelName?? Options.ChannelIndex.ToString()}', Mode={Options.ProtocolMode}...");
            _channel = ChannelSlot.Acquire(_devicePtr + "|" + options.ChannelIndex);
            try
            {
                // Opening and the last close of one native channel must not interleave: a close
                // that still sees itself as the last user would reset the channel this bus has
                // just started.
                lock (_channel)
                {
                    ApplyConfig(options);

                    /*
                    if (ZLGCAN.ZCAN_GetDeviceInf(_devicePtr, out var deviceInfo) == ZlgErr.StatusOk)
                    {
                        if (deviceInfo.can_Num >= options.ChannelIndex)
                        {
                        }
                    }
                    */
                    ZLGCAN.ZCAN_CHANNEL_INIT_CONFIG config = new ZLGCAN.ZCAN_CHANNEL_INIT_CONFIG
                    {
                        can_type = options.ProtocolMode == CanProtocolMode.Can20 ? 0U : 1U,
                    };
                    if (device.Options.DeviceType == ZlgDeviceType.ZCAN_USBCANFD_100U ||
                        device.Options.DeviceType == ZlgDeviceType.ZCAN_USBCANFD_200U ||
                        device.Options.DeviceType == ZlgDeviceType.ZCAN_USBCANFD_400U ||
                        device.Options.DeviceType == ZlgDeviceType.ZCAN_USBCANFD_800U ||
                        device.Options.DeviceType == ZlgDeviceType.ZCAN_USBCANFD_MINI)
                    {
                        config.can_type = 1U;
                    }
                    CanKitLogger.LogInformation($"ZLG: Initializing on '{options.ChannelIndex}', Mode={options.ProtocolMode}, Features={Options.Features}");
                    uint accCode = 0;
                    uint accMask = 0xffffffff;
                    byte filterIdType = 0;
                    if (options.Filter.FilterRules.Count > 0)
                    {
                        if (options.Filter.FilterRules[0] is FilterRule.Mask mask)
                        {
                            accCode = mask.AccCode;
                            accMask = mask.AccMask;
                            filterIdType = (byte)mask.FilterIdType;
                        }
                    }

                    // `config.config` is a union: only the member selected by can_type may be written,
                    // because filter/mode sit at different offsets in the two views.
                    if (config.can_type == 0U)
                    {
                        config.config.can.acc_code = accCode;
                        config.config.can.acc_mask = accMask;
                        config.config.can.filter = filterIdType;
                        // The USBCAN-xE-U family only defines 0 (normal) and 1 (listen-only) here.
                        config.config.can.mode = IsXeUFamily
                            ? (options.WorkMode == ChannelWorkMode.ListenOnly ? (byte)1 : (byte)0)
                            : (byte)options.WorkMode;
                    }
                    else
                    {
                        config.config.canfd.acc_code = accCode;
                        config.config.canfd.acc_mask = accMask;
                        config.config.canfd.filter = filterIdType;
                        // canfd.mode only defines 0 (normal) and 1 (listen-only). Echo is requested per
                        // frame through transmit_type and must not leak into this field.
                        config.config.canfd.mode = options.WorkMode == ChannelWorkMode.ListenOnly ? (byte)1 : (byte)0;
                    }


                    var handle = ZLGCAN.ZCAN_InitCAN(device.NativeHandler, (uint)Options.ChannelIndex, ref config);
                    handle.SetDevice(device.NativeHandler.DangerousGetHandle());
                    _handle = handle;
                    NativeHandle = new BusNativeHandle(_handle.DangerousGetHandle());
                    ZlgErr.ThrowIfInvalid(handle, nameof(ZLGCAN.ZCAN_InitCAN));
                    CanKitLogger.LogInformation("ZLG: Initialize succeeded.");

                    // The documented USBCAN-xE-U sequence goes straight from ZCAN_InitCAN to
                    // ZCAN_StartCAN, so the channel is not reset in between on those devices.
                    if (!IsXeUFamily)
                    {
                        try
                        {
                            Reset();
                        }
                        catch { /*ignore*/ }
                    }

                    ApplyConfigAfterInit(options);

                    ZlgErr.ThrowIfError(ZLGCAN.ZCAN_StartCAN(_handle), nameof(ZLGCAN.ZCAN_StartCAN), _handle);

                    // Drop periodic send tables left over from an earlier session. This runs after
                    // ZCAN_StartCAN because setting the property before ZCAN_InitCAN makes the start
                    // fail on classic devices. It is skipped for USBCAN-xE-U: on a USBCAN-2E-U the
                    // channel neither sent nor received after this call, even when placed after the start.
                    if (!IsXeUFamily)
                    {
                        TryClearAutoSend(options.ChannelIndex);
                    }
                    _transceiver = transceiver;
                    CanKitLogger.LogDebug("ZLG: Initial options applied.");
                    _channel.Users++;
                    _registered = true;
                }

                StartReceiveLoop();
            }
            catch (Exception ex)
            {
                // A constructor that throws is never disposed, so give the channel slot back here.
                lock (_channel)
                {
                    if (_registered) _channel.Users--;
                }
                _channel.Release();
                if (NativeLibraryLoad.IsFailure(ex))
                    throw ZlgCanException.NativeLibraryNotFound("Open", ex);
                throw;
            }
        }

        // Shared state of one native channel. Opening the same endpoint twice yields two buses
        // on one channel; the slot is their common lock and counts how many of them are open.
        private sealed class ChannelSlot
        {
            private static readonly Dictionary<string, ChannelSlot> Slots = new();
            private readonly string _key;
            private int _holders;

            private ChannelSlot(string key) => _key = key;

            // Buses that completed their open sequence. Guarded by locking the slot.
            public int Users;

            public static ChannelSlot Acquire(string key)
            {
                lock (Slots)
                {
                    if (!Slots.TryGetValue(key, out var slot))
                    {
                        slot = new ChannelSlot(key);
                        Slots[key] = slot;
                    }
                    slot._holders++;
                    return slot;
                }
            }

            // The slot stays registered while any bus holds it, including one that is still
            // opening, so all of them keep locking the same object.
            public void Release()
            {
                lock (Slots)
                {
                    if (--_holders == 0) Slots.Remove(_key);
                }
            }
        }

        public ZlgChannelHandle Handle => _handle;

        public void AttachOwner(IDisposable owner)
        {
            _owner = owner;
        }

        public BusNativeHandle NativeHandle { get; }

        // PCI-50x0-U and USBCAN-xE-U share one property table in the ZLG manual (section 3.3.4):
        // baud_rate before ZCAN_InitCAN, filters after it, clear_auto_send after ZCAN_StartCAN.
        // They have no work_mode or initenal_resistance property.
        private bool IsXeUFamily =>
            _deviceType == ZlgDeviceKind.ZCAN_PCI5010U ||
            _deviceType == ZlgDeviceKind.ZCAN_PCI5020U ||
            _deviceType == ZlgDeviceKind.ZCAN_USBCAN_E_U ||
            _deviceType == ZlgDeviceKind.ZCAN_USBCAN_2E_U ||
            _deviceType == ZlgDeviceKind.ZCAN_USBCAN_4E_U ||
            _deviceType == ZlgDeviceKind.ZCAN_USBCAN_8E_U;

        // Unlike the CAN FD families, these devices apply an auto_send entry immediately.
        // Their property table does not expose apply_auto_send, so issuing it fails even
        // though the entry itself was accepted.
        internal bool AutoSendAppliesImmediately =>
            _deviceType == ZlgDeviceKind.ZCAN_USBCAN_2E_U ||
            _deviceType == ZlgDeviceKind.ZCAN_USBCAN_4E_U ||
            _deviceType == ZlgDeviceKind.ZCAN_USBCAN_8E_U;

        // Sets a property whose rejection is not fatal and records the rejection for diagnosis.
        private void SetOptionalValue(string name, string value)
        {
            var status = ZLGCAN.ZCAN_SetValue(_devicePtr, Options.ChannelIndex + "/" + name, value);
            if (status != ZlgErr.StatusOk)
            {
                CanKitLogger.LogDebug($"ZLG: optional property '{name}'={value} was not applied (status {status}).");
            }
        }

        // Logs the first rejected transmit of a streak so a channel that opens but cannot send
        // is visible in the debug log without flooding it.
        private int TraceTransmit(int accepted, bool hadFrames)
        {
            if (accepted > 0)
            {
                _txRejectLogged = false;
            }
            else if (hadFrames && !_txRejectLogged)
            {
                _txRejectLogged = true;
                CanKitLogger.LogDebug(
                    $"ZLG: transmit accepted no frames on channel {Options.ChannelIndex} " +
                    $"(DeviceType={_deviceType}, WorkMode={Options.WorkMode}, Protocol={Options.ProtocolMode}).");
            }
            return accepted;
        }

        private void TryClearAutoSend(int channelIndex)
        {
            // Best effort: this only cleans up stale state, so a device that rejects the
            // property must not prevent the channel from opening.
            try
            {
                var status = ZLGCAN.ZCAN_SetValue(_devicePtr, channelIndex + "/clear_auto_send", "0");
                if (status != ZlgErr.StatusOk)
                {
                    CanKitLogger.LogDebug($"ZLG: clear_auto_send was not applied (status {status}).");
                }
            }
            catch (Exception ex) when (!NativeLibraryLoad.IsFailure(ex))
            {
                CanKitLogger.LogDebug($"ZLG: clear_auto_send failed: {ex.Message}");
            }
        }

        public void Reset()
        {
            ThrowIfDisposed();
            ZlgErr.ThrowIfError(ZLGCAN.ZCAN_ResetCAN(_handle), nameof(ZLGCAN.ZCAN_ResetCAN), _handle);
            (_transceiver as ZlgCanFdTransceiver)?.ClearStaged();
        }


        public void ClearBuffer()
        {
            ThrowIfDisposed();
            ZlgErr.ThrowIfError(ZLGCAN.ZCAN_ClearBuffer(_handle), nameof(ZLGCAN.ZCAN_ClearBuffer), _handle);
            (_transceiver as ZlgCanFdTransceiver)?.ClearStaged();
        }

        public int Transmit(IEnumerable<CanFrame> frames, int _ = 0)
        {
            ThrowIfDisposed();
            if (frames is ICollection<CanFrame> known)
            {
                return TraceTransmit(_transceiver.Transmit(this, frames), known.Count > 0);
            }

            // A lazy sequence only reveals whether it had frames while it is enumerated.
            var counted = new CountingFrames(frames);
            return TraceTransmit(_transceiver.Transmit(this, counted), counted.Count > 0);
        }

        private sealed class CountingFrames(IEnumerable<CanFrame> inner) : IEnumerable<CanFrame>
        {
            public int Count { get; private set; }

            public IEnumerator<CanFrame> GetEnumerator()
            {
                foreach (var frame in inner)
                {
                    Count++;
                    yield return frame;
                }
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public int Transmit(ReadOnlySpan<CanFrame> frames, int _ = 0)
        {
            ThrowIfDisposed();
            return TraceTransmit(_transceiver.Transmit(this, frames), frames.Length > 0);
        }

        public int Transmit(CanFrame[] frames, int _ = 0)
            => Transmit(frames.AsSpan());

        public int Transmit(ArraySegment<CanFrame> frames, int _ = 0)
            => Transmit(frames.AsSpan());

        public int Transmit(in CanFrame frame)
            => TraceTransmit(_transceiver.Transmit(this, frame), true);

        public IPeriodicTx TransmitPeriodic(CanFrame frame, PeriodicTxOptions options)
        {
            ThrowIfDisposed();
            if ((Options.Features & CanFeature.CyclicTx) != 0)
            {
                lock (_autoSendGate)
                {
                    ThrowIfDisposed();
                    if (GetAutoSendIndex(false) < MaxFilterCount)
                    {
                        // The constructor registers the transmit with this bus.
                        return new ZlgPeriodicTx(this, frame, options);
                    }
                    if ((Options.EnabledSoftwareFallback & CanFeature.CyclicTx) == 0)
                    {
                        throw new CanBusException(CanKitErrorCode.FeatureNotSupported,
                            $"ZlgCan Bus only supported {MaxFilterCount} set of filters.");
                    }
                }
            }
            if ((Options.EnabledSoftwareFallback & CanFeature.CyclicTx) != 0)
                return SoftwarePeriodicTx.Start(this, frame, options);
            throw new CanFeatureNotSupportedException(CanFeature.CyclicTx, Options.Features);
        }

        public float BusUsage()
        {
            CanKitErr.ThrowIfNotSupport(Options.Features, CanFeature.BusUsage);
            var ret = ZLGCAN.ZCAN_GetValue(Handle.DeviceHandle, $"{Options.ChannelIndex}/get_bus_usage/1");
            if (ret != IntPtr.Zero)
            {
                var busUsage = Marshal.PtrToStructure<ZLGCAN.BusUsage>(ret);
                return busUsage.nBusUsage/ 100f;
            }
            else
            {
                return 0;
            }
        }

        public CanErrorCounters ErrorCounters()
        {
            //CanKitErr.ThrowIfNotSupport(Options.Features, CanFeature.ErrorCounters); always true

            ZLGCAN.ZCAN_ReadChannelErrInfo(_handle, out var errInfo);
            return new CanErrorCounters()
            {
                TransmitErrorCounter = errInfo.passive_ErrData[1],
                ReceiveErrorCounter = errInfo.passive_ErrData[2]
            };
        }

        public IEnumerable<CanReceiveData> Receive(int count = 1, int timeOut = 0)
        {
            ThrowIfDisposed();

            // To prevent cross-handler contention when subscribing to FrameReceived or ErrorFrameReceived, handle all messages asynchronously.
            return ReceiveAsync(count, timeOut).GetAwaiter().GetResult();

        }

        public bool ReadErrorInfo(out ICanErrorInfo? errorInfo)
        {
            errorInfo = null;
            if (ZLGCAN.ZCAN_ReadChannelErrInfo(_handle, out var errInfo) != ZlgErr.StatusOk ||
                errInfo.error_code == 0)
                return false;
            errorInfo = ZlgErr.ToErrorInfo(errInfo);
            return true;

        }

        public void Dispose()
        {
            // Atomic entry: two concurrent Dispose calls must not both give the channel back.
            if (Interlocked.Exchange(ref _disposeEntered, 1) != 0)
            {
                return;
            }
            try
            {
                // Periodic operations use the same gate as creation and updates. Stop their
                // hardware entries before the native device handle can be released or recycled.
                lock (_autoSendGate)
                {
                    foreach (var periodic in _periodicTransmits)
                    {
                        periodic.StopWhileLocked(stopHardware: true);
                    }
                    _periodicTransmits.Clear();
                    _autoSendIndexes.Clear();
                    _isDisposed = true;
                }
                _asyncRx.Complete();
                // Only disposal discards buffered frames; fault shutdown leaves them readable.
                _asyncRx.Clear();
                try
                {
                    StopReceiveLoop();
                }
                catch (CanKitException ex)
                {
                    CanKitLogger.LogWarning("Failed to stop the receive loop during dispose.", ex);
                }
            }
            finally
            {
                // Everything below must run even if stopping the loop or a log handler threw:
                // otherwise the channel would stay on the bus and its slot would never be freed.
                try
                {
                    ReleaseChannel();
                }
                finally
                {
                    try { _owner?.Dispose(); } catch { /*Ignored*/ }
                    _owner = null;
                }
            }
        }

        private void ReleaseChannel()
        {
            uint? failedStatus = null;
            try
            {
                // Reset() cannot be used here: the bus is already marked as disposed, so it would
                // throw before reaching the driver and the channel would stay on the bus. A reset
                // channel needs ZCAN_StartCAN again, so it is left alone while another bus still
                // uses it.
                lock (_channel)
                {
                    if (--_channel.Users == 0)
                    {
                        var status = ZLGCAN.ZCAN_ResetCAN(_handle);
                        if (status != ZlgErr.StatusOk) failedStatus = status;
                    }
                }
            }
            finally
            {
                _channel.Release();
            }

            if (failedStatus is not null)
            {
                CanKitLogger.LogWarning($"Failed to reset CAN channel during dispose (status {failedStatus}).");
            }
        }

        public ZlgBusRtConfigurator Options { get; }

        IBusRTOptionsConfigurator ICanBus.Options => Options;

        public event EventHandler<CanReceiveData> FrameReceived
        {
            add
            {
                lock (_evtGate)
                {
                    _frameReceived += value;
                }
            }
            remove
            {
                lock (_evtGate)
                {
                    _frameReceived -= value;
                }
            }
        }

        public event EventHandler<CanReceiveDataView>? FrameObserved
        {
            add
            {
                lock (_evtGate)
                {
                    _frameObserved += value;
                }
            }
            remove
            {
                lock (_evtGate)
                {
                    _frameObserved -= value;
                }
            }
        }

        public event EventHandler<Exception>? FaultOccurred;


        public event EventHandler<Exception>? BackgroundExceptionOccurred;


        public event EventHandler<ICanErrorInfo> ErrorFrameReceived
        {
            add
            {
                if (!Options.AllowErrorInfo)
                {
                    throw new CanBusConfigurationException("ErrorOccurred subscription requires AllowErrorInfo=true in options.");
                }
                lock (_evtGate)
                {
                    _errorOccurred += value;
                }
            }
            remove
            {
                if (!Options.AllowErrorInfo)
                {
                    throw new CanBusConfigurationException("ErrorOccurred subscription requires AllowErrorInfo=true in options.");
                }
                lock (_evtGate)
                {
                    _errorOccurred -= value;
                }
            }
        }

        public BusState BusState
        {
            get
            {
                ThrowIfDisposed();
                if (ReadErrorInfo(out var info) && info is not null)
                {
                    if ((info.Type & FrameErrorType.BusOff) != 0)
                        return BusState.BusOff;
                    var cs = info.ControllerStatus;
                    if ((cs & (CanControllerStatus.RxPassive | CanControllerStatus.TxPassive)) != 0)
                        return BusState.ErrPassive;
                    if ((cs & (CanControllerStatus.RxWarning | CanControllerStatus.TxWarning)) != 0)
                        return BusState.ErrWarning;
                    // Error diagnostics without controller fault evidence do not
                    // establish that the controller is error-active.
                    return BusState.Unknown;
                }

                return BusState.Unknown;
            }
        }

        private void ApplyBitRate(ZlgBusOptions zlgOption)
        {
            if (zlgOption.ProtocolMode == CanProtocolMode.CanFd)
            {
                ZLGCAN.ZCAN_SetValue(_devicePtr, Options.ChannelIndex + "/canfd_standard", "0");
                var arbitrationRate = zlgOption.BitTiming.Fd?.Nominal.Bitrate
                                      ?? throw new CanBusConfigurationException(
                                          "Arbitration bitrate must be specified when configuring CAN FD timing.");
                var dataRate = zlgOption.BitTiming.Fd?.Data.Bitrate
                               ?? throw new CanBusConfigurationException(
                                   "Data bitrate must be specified when configuring CAN FD timing.");

                if (!Enum.IsDefined(typeof(ZlgBaudRate), arbitrationRate) ||
                    !Enum.IsDefined(typeof(ZlgDataDaudRate), dataRate))
                {
                    throw new CanBusConfigurationException(
                        $"Unsupported ZLG CAN FD bitrate setting: abit={arbitrationRate} bps, dbit={dataRate} bps.");
                }

                ZlgErr.ThrowIfError(
                    ZLGCAN.ZCAN_SetValue(
                        _devicePtr,
                        Options.ChannelIndex + "/canfd_abit_baud_rate",
                        arbitrationRate.ToString()),
                    "ZCAN_SetValue(canfd_abit_baud_rate)");

                ZlgErr.ThrowIfError(
                    ZLGCAN.ZCAN_SetValue(
                        _devicePtr,
                        Options.ChannelIndex + "/canfd_dbit_baud_rate",
                        dataRate.ToString()),
                    "ZCAN_SetValue(canfd_dbit_baud_rate)");
            }
            else
            {
                var bitRate = zlgOption.BitTiming.Classic?.Nominal.Bitrate
                              ?? throw new CanBusConfigurationException(
                                  "Bitrate must be specified when configuring classic CAN timing.");

                if (!Enum.IsDefined(typeof(ZlgBaudRate), bitRate))
                {
                    throw new CanBusConfigurationException(
                        $"Unsupported ZLG classic bitrate: {bitRate} bps.");
                }

                if ((Options.Features & CanFeature.CanFd) != 0)
                {
                    ZlgErr.ThrowIfError(
                        ZLGCAN.ZCAN_SetValue(
                            _devicePtr,
                            Options.ChannelIndex + "/canfd_abit_baud_rate", bitRate.ToString()),
                        "ZCAN_SetValue(canfd_abit_baud_rate)");
                }
                else
                {
                    ZlgErr.ThrowIfError(
                        ZLGCAN.ZCAN_SetValue(
                            _devicePtr,
                            Options.ChannelIndex + "/baud_rate", bitRate.ToString()),
                        "ZCAN_SetValue(baud_rate)");
                }
            }
        }

        internal void ApplyConfig(ICanOptions options)
        {
            if (options is not ZlgBusOptions zlgOption)
            {
                throw new CanOptionTypeMismatchException(
                    CanKitErrorCode.ChannelOptionTypeMismatch,
                    typeof(ZlgBusOptions),
                    options.GetType(),
                    $"channel {Options.ChannelIndex}");
            }

            if (zlgOption.MergeReceive.HasValue && zlgOption.ZlgFeatures.HasFlag(ZlgFeature.MergeReceive))
            {
                ZlgErr.ThrowIfError(
                    ZLGCAN.ZCAN_SetValue(
                        _devicePtr,
                        Options.ChannelIndex + "/set_device_recv_merge",
                        zlgOption.MergeReceive.Value ? "1" : "0"),
                    "ZCAN_SetValue(set_device_recv_merge)");
            }

            if (!zlgOption.ZlgFeatures.HasFlag(ZlgFeature.SkipBitRate))
            {
                ApplyBitRate(zlgOption);
            }

            if (!IsXeUFamily)
            {
                SetOptionalValue("work_mode", ((int)zlgOption.WorkMode).ToString());
                SetOptionalValue("initenal_resistance", Options.InternalResistance ? "1" : "0");
            }

            if ((Options.Features & CanFeature.TxRetryPolicy) != 0)
            {
                ZlgErr.ThrowIfError(
                    ZLGCAN.ZCAN_SetValue(_devicePtr,
                        Options.ChannelIndex + "/set_tx_retry_policy",
                        Options.TxRetryPolicy == TxRetryPolicy.NoRetry ? "1" : "2"),
                    "ZCAN_SetValue(tx_retry_policy)");
            }

        }
        public void ApplyConfigAfterInit(ICanOptions options)
        {
            var zlgOption = (ZlgBusOptions)options;
            if (!IsXeUFamily)
            {
                SetOptionalValue("initenal_resistance", Options.InternalResistance ? "1" : "0");
            }
            if (zlgOption.Filter.FilterRules.Count > 0)
            {
                if (zlgOption.Filter.FilterRules[0] is FilterRule.Mask mask
#if !FAKE
                    && (options.Features & CanFeature.MaskFilter) != 0
#endif
                    )
                {
                    ZlgErr.ThrowIfError(
                        ZLGCAN.ZCAN_SetValue(
                            _devicePtr,
                            Options.ChannelIndex + "/acc_code", $"0x{mask.AccCode:X}"),
                        "ZCAN_SetValue(acc_code)");
                    ZlgErr.ThrowIfError(
                        ZLGCAN.ZCAN_SetValue(
                            _devicePtr,
                            Options.ChannelIndex + "/acc_mask", $"0x{mask.AccMask:X}"),
                        "ZCAN_SetValue(acc_mask)");

                    foreach (var rule in zlgOption.Filter.FilterRules.Skip(1))
                    {
                        if (zlgOption.EnabledSoftwareFallback.HasFlag(CanFeature.RangeFilter))
                        {
                            zlgOption.Filter.SoftwareFilterRules.Add(rule);
                        }
                    }
                }
                else
                {
                    foreach (var rule in zlgOption.Filter.FilterRules)
                    {
                        if (rule is not FilterRule.Range range || !zlgOption.Features.HasFlag(CanFeature.RangeFilter))
                        {
                            zlgOption.Filter.SoftwareFilterRules.Add(rule);
                            continue;
                        }
                        ZlgErr.ThrowIfError(
                            ZLGCAN.ZCAN_SetValue(
                                _devicePtr,
                                Options.ChannelIndex + "/filter_mode",
                                ((int)range.FilterIdType).ToString()),
                            "ZCAN_SetValue(filter_mode)");
                        ZlgErr.ThrowIfError(
                            ZLGCAN.ZCAN_SetValue(
                                _devicePtr,
                                Options.ChannelIndex + "/filter_start", $"0x{range.From:X}"),
                            "ZCAN_SetValue(filter_start)");
                        ZlgErr.ThrowIfError(
                            ZLGCAN.ZCAN_SetValue(
                                _devicePtr,
                                Options.ChannelIndex + "/filter_end", $"0x{range.To:X}"),
                            "ZCAN_SetValue(filter_end)");
                    }

                    if (zlgOption.Features.HasFlag(CanFeature.RangeFilter))
                    {
                        ZlgErr.ThrowIfError(
                            ZLGCAN.ZCAN_SetValue(
                                _devicePtr,
                                Options.ChannelIndex + "/filter_ack",
                                "1"),
                            "ZCAN_SetValue(filter_ack)");
                    }
                }
                // Cache software filter predicate for polling loop
                _useSoftwareFilter = (Options.EnabledSoftwareFallback & CanFeature.Filters) != 0
                                     && Options.Filter.SoftwareFilterRules.Count > 0;
                _softwareFilterPredicate = _useSoftwareFilter
                    ? FilterRule.Build(Options.Filter.SoftwareFilterRules)
                    : null;
            }
            if ((Options.Features & CanFeature.BusUsage) != 0)
            {
                ZlgErr.ThrowIfError(
                    ZLGCAN.ZCAN_SetValue(_devicePtr,
                        Options.ChannelIndex + "/set_bus_usage_period",
                        Options.BusUsagePeriodTime.ToString()),
                    "ZCAN_SetValue(bus_usage_period)");
                ZlgErr.ThrowIfError(
                    ZLGCAN.ZCAN_SetValue(_devicePtr,
                        Options.ChannelIndex + "/set_bus_usage_enable",
                        Options.BusUsageEnabled ? "1" : "0"),
                    "ZCAN_SetValue(bus_usage_enable)");
            }

        }


        public int GetReceiveCount()
        {
            ThrowIfDisposed();

            var count = (int)ZLGCAN.ZCAN_GetReceiveNum(_handle, (byte)((byte)(Options.ProtocolMode)-1));
            // A CAN FD channel keeps received classic frames in the separate CAN queue (type 0).
            // Frames it already read but has not delivered yet are pending as well.
            if (_transceiver is ZlgCanFdTransceiver fd)
                count += (int)ZLGCAN.ZCAN_GetReceiveNum(_handle, 0) + fd.StagedCount;
            return count;
        }

        private void ThrowIfDisposed()
        {
            if (_isDisposed)
                throw new CanBusDisposedException();
        }

        private void StartReceiveLoop()
        {

            _pollCts = new CancellationTokenSource();
            var token = _pollCts.Token;

            _pollTask = Task.Factory.StartNew(
                () => PollLoop(token),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
        }

        private void StopReceiveLoop()
        {
            // Take the loop state over atomically. Dispose and the fault path of the poll loop
            // can get here at the same time, and CancellationTokenSource.Dispose must not run
            // concurrently on the same instance (NullReferenceException on .NET Framework).
            var cts = Interlocked.Exchange(ref _pollCts, null);
            var task = Interlocked.Exchange(ref _pollTask, null);
            if (cts is null) return;

            try
            {
                cts.Cancel();
                // Never wait for the poll loop from the poll loop itself.
                if (task != null && Task.CurrentId != task.Id)
                    task.Wait(500);
            }
            catch { /* ignore on shutdown */ }
            finally
            {
                // The loop still uses the token for its cancellable delay; release the source
                // only after the loop has left.
                if (task is null || task.IsCompleted)
                {
                    cts.Dispose();
                }
                else
                {
                    task.ContinueWith(
                        static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                        cts,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                CanKitLogger.LogDebug("ZLG: Poll loop stopped.");
            }
        }

        private void PollLoop(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();

                    const int batch = 64;
                    var count = GetReceiveCount();
                    if (count > 0)
                    {
                        var frames = _transceiver.Receive(this, Math.Min(count, batch));
                        var pred = _useSoftwareFilter ? _softwareFilterPredicate : null;
                        foreach (var frame in frames)
                        {
                            if (_useSoftwareFilter && pred is not null && !pred(frame.CanFrame))
                            {
                                continue;
                            }

                            try
                            {
                                var evSnap = Volatile.Read(ref _frameReceived);
                                evSnap?.Invoke(this, frame);
                            }
                            catch (Exception e)
                            {
                                _exceptions.Report(
                                    e,
                                    CanExceptionSource.SubscriberCallback,
                                    severity: _exceptionPolicy.SubscriberCallbackSeverity,
                                    message: "ZLG FrameReceived handler threw an exception.");
                            }

                            try
                            {
                                var evSnap = Volatile.Read(ref _frameObserved);
                                evSnap?.Invoke(this, new CanReceiveDataView(frame));
                            }
                            catch (Exception e)
                            {
                                _exceptions.Report(
                                    e,
                                    CanExceptionSource.SubscriberCallback,
                                    severity: _exceptionPolicy.SubscriberCallbackSeverity,
                                    message: "ZLG FrameObserved handler threw an exception.");
                            }
                            _asyncRx.Publish(frame);
                        }
                    }
                    else
                    {
                        PreciseDelay.Delay(TimeSpan.FromMilliseconds(Math.Max(1, Options.PollingInterval)), ct: token);
                    }
                    var errSnap = Volatile.Read(ref _errorOccurred);
                    if (errSnap != null && ReadErrorInfo(out var errInfo))
                    {
                        try
                        {
                            errSnap.Invoke(this, errInfo!);
                        }
                        catch (Exception e)
                        {
                            _exceptions.Report(
                                e,
                                CanExceptionSource.SubscriberCallback,
                                severity: _exceptionPolicy.SubscriberCallbackSeverity,
                                message: "ZLG ErrorFrameReceived handler threw an exception.");
                        }
                    }
                }
            }
            catch (OperationCanceledException ex)
            {
                _exceptions.Report(
                    ex,
                    CanExceptionSource.BackgroundLoop,
                    message: "ZlgCAN poll loop canceled.");
            }
            catch (CanBusDisposedException) when (_isDisposed)
            {
                // Dispose() marks the bus as disposed before it stops this loop, so a poll can
                // run into the disposed check. That is a normal shutdown, not a fault.
            }
            catch (Exception ex)
            {
                // 非预期异常：记录日志，通知故障并退出循环
                _asyncRx.Complete(ex);
                _exceptions.Report(
                    ex,
                    CanExceptionSource.BackgroundLoop,
                    severity: CanExceptionSeverity.Fault,
                    message: "ZLG poll loop faulted.");
            }
        }

        public Task<int> TransmitAsync(IEnumerable<CanFrame> frames, int timeOut = 0,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Transmit(frames, timeOut));

        public Task<int> TransmitAsync(CanFrame frame, CancellationToken cancellationToken = default)
            => Task.FromResult(Transmit(frame));

        public async Task<IReadOnlyList<CanReceiveData>> ReceiveAsync(int count = 1, int timeOut = 0, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            return await _asyncRx.ReceiveBatchAsync(count, timeOut, cancellationToken).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<CanReceiveData> GetFramesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            await foreach (var item in _asyncRx.ReadAllAsync(cancellationToken))
            {
                yield return item;
            }

        }

        // Guards creation, update, stop and bus disposal of hardware periodic transmits.
        internal object PeriodicGate => _autoSendGate;

        // Caller holds PeriodicGate.
        internal void RegisterPeriodicWhileLocked(ZlgPeriodicTx periodic)
        {
            ThrowIfDisposed();
            _periodicTransmits.Add(periodic);
        }

        internal int GetAutoSendIndex(bool add = true)
        {
            ThrowIfDisposed();
            int x = 0;
            lock (_autoSendGate)
            {
                while (true)
                {
                    if (!_autoSendIndexes.Contains(x))
                        break;
                    x++;
                }

                if (add)
                    _autoSendIndexes.Add(x);
            }
            return x;
        }

        internal bool FreeAutoSendIndex(int index)
        {
            lock (_autoSendGate)
            {
                return _autoSendIndexes.Remove(index);
            }

        }

        internal void StopPeriodic(ZlgPeriodicTx periodic)
        {
            lock (_autoSendGate)
            {
                periodic.StopWhileLocked(stopHardware: !_isDisposed);
                // Stop and Dispose can both get here. Give the index back only once: after the
                // first call it may already belong to a newer periodic transmit.
                if (_periodicTransmits.Remove(periodic))
                {
                    _autoSendIndexes.Remove(periodic.Index);
                }
            }
        }

        internal void UpdatePeriodic(
            ZlgPeriodicTx periodic,
            CanFrame? frame,
            TimeSpan? period,
            int? repeatCount)
        {
            lock (_autoSendGate)
            {
                ThrowIfDisposed();
                if (!_periodicTransmits.Contains(periodic)) throw new CanBusDisposedException();
                periodic.UpdateWhileLocked(frame, period, repeatCount);
            }
        }

        private int MaxFilterCount
        {
            get => _deviceType switch
            {
                ZlgDeviceKind.ZCAN_USBCANFD_100U or ZlgDeviceKind.ZCAN_USBCANFD_200U
                    or ZlgDeviceKind.ZCAN_USBCANFD_400U => 100,
                ZlgDeviceKind.ZCAN_USBCANFD_800U => 32,
                ZlgDeviceKind.ZCAN_USBCAN_2E_U or ZlgDeviceKind.ZCAN_USBCAN_4E_U
                    or ZlgDeviceKind.ZCAN_USBCAN_8E_U => 32,
                _ => int.MaxValue, //Unknown
            };
        }
    }
}
