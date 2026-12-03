using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI;
using CanKit.Abstractions.SPI.Common;
using CanKit.Adapter.CANsub.Protocol;
using CanKit.Core.Definitions;
using CanKit.Core.Diagnostics;
using CanKit.Core.Exceptions;
using CanKit.Core.Utils;

namespace CanKit.Adapter.CANsub;

/// <summary>
/// One channel of a CSS Electronics CANsub. Opening configures the channel through the device REST API and connects
/// the channel WebSocket; frames are exchanged over the WebSocket.
/// </summary>
public sealed class CanSubBus : ICanBus<CanSubBusRtConfigurator>, IOwnership
{
    /// <summary>CANsub CAN clock (Bosch M_CAN).</summary>
    private const uint ClockMHz = 80;
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);

    private static readonly BitTimingLimits NominalLimits = new()
    {
        NtqMin = 8,
        NtqMax = 80,
        BrpMax = 512,
        Tseg1Max = 256,
        Tseg2Max = 128,
        SjwMax = 128
    };

    private static readonly BitTimingLimits DataLimits = new()
    {
        NtqMin = 5,
        NtqMax = 25,
        BrpMax = 32,
        Tseg1Max = 32,
        Tseg2Max = 16,
        SjwMax = 16
    };

    private readonly CanSubConnection _connection;
    private readonly AsyncFramePipe<CanReceiveData> _asyncRx;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Task _receiveLoop;
    private readonly Func<CanFrame, bool>? _softwareFilter;
    private readonly object _rxGate = new();
    private readonly CanExceptionPolicy _exceptionPolicy;
    private readonly CanBusExceptionDispatcher _exceptions;
    private readonly ITransceiver _transceiver;
    private readonly object _evtGate = new();
    private EventHandler<ICanErrorInfo>? _errorOccurred;
    private IDisposable? _owner;
    private volatile bool _closing;
    private bool _disposed;

    internal CanSubBus(IBusOptions options, ITransceiver transceiver)
    {
        Options = new CanSubBusRtConfigurator();
        Options.Init((CanSubBusOptions)options);
        _transceiver = transceiver;
        _asyncRx = new AsyncFramePipe<CanReceiveData>(
            Options.AsyncBufferCapacity > 0 ? Options.AsyncBufferCapacity : null,
            static data => data.CanFrame.Dispose());
        _exceptionPolicy = options.ExceptionPolicy ?? CanExceptionPolicy.Default;
        _exceptions = new CanBusExceptionDispatcher(
            "CANsub CAN bus",
            _exceptionPolicy,
            raiseBackground: ex =>
            {
                try { Volatile.Read(ref BackgroundExceptionOccurred)?.Invoke(this, ex); } catch { /*ignore*/ }
            },
            raiseFault: ex =>
            {
                try { Volatile.Read(ref FaultOccurred)?.Invoke(this, ex); } catch { /*ignore*/ }
            },
            stopBackground: () => { },
            failAsyncReceivers: ex =>
            {
                try { _asyncRx.ExceptionOccured(ex); } catch { /*ignore*/ }
            });
        _softwareFilter = Options.Filter.SoftwareFilterRules.Count > 0
            ? FilterRule.Build(Options.Filter.SoftwareFilterRules)
            : null;

        var address = Options.Address;
        var channel = Options.ChannelIndex;
        var port = ((CanSubBusOptions)options).Port;
        if (string.IsNullOrWhiteSpace(address))
            throw new CanBusConfigurationException("CANsub address is not set.");
        if (channel is < 1 or > 4)
            throw new CanBusConfigurationException($"Invalid CANsub channel {channel} (1-4).");
        if (port is < 1 or > 65535)
            throw new CanBusConfigurationException($"Invalid CANsub port {port}.");
        _connection = new CanSubConnection(address, port, channel);
        try
        {
            _connection.Open(PhyJson(Options.ProtocolMode, Options.BitTiming, Options.WorkMode, Options.AllowErrorInfo),
                FiltersJson(Options.Filter.FilterRules));
        }
        catch (Exception ex)
        {
            _connection.Dispose();
            throw new CanBusException(CanKitErrorCode.ChannelInitializationFailed,
                $"Opening CANsub {address} channel {channel} failed: {ex.Message}", innerException: ex);
        }
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>Channel configuration for <c>PUT /api/can/{channel}/phy</c>.</summary>
    internal static string PhyJson(CanProtocolMode protocol, CanBusTiming timing, ChannelWorkMode workMode,
        bool errorFrames)
    {
        BitTimingSegments nominal, data;
        if (protocol == CanProtocolMode.CanFd)
        {
            var fd = timing.Fd ?? CanBusTiming.FdDefault(500_000, 2_000_000).Fd!.Value;
            nominal = Segments(fd.Nominal, 500_000, NominalLimits);
            data = Segments(fd.Data, 2_000_000, DataLimits);
        }
        else
        {
            var classic = timing.Classic ?? CanBusTiming.ClassicDefault().Classic!.Value;
            nominal = Segments(classic.Nominal, 500_000, NominalLimits);
            // The device needs a data phase timing; classic frames never use it (device default, 1 Mbit/s).
            data = new BitTimingSegments(4, 15, 4, 4);
        }

        static string Json(BitTimingSegments s) => string.Format(CultureInfo.InvariantCulture,
            "{{\"brp\":{0},\"seg1\":{1},\"seg2\":{2},\"sjw\":{3}}}", s.Brp, s.Tseg1, s.Tseg2, s.Sjw);
        static string Bool(bool b) => b ? "true" : "false";

        return $"{{\"listen_only\":{Bool(workMode == ChannelWorkMode.ListenOnly)},\"auto_reset\":true," +
               $"\"error_frames\":{Bool(errorFrames)},\"tx_ack_frames\":{Bool(workMode == ChannelWorkMode.Echo)}," +
               $"\"timing\":{Json(nominal)},\"timing_data\":{Json(data)}}}";
    }

    private static BitTimingSegments Segments(CanPhaseTiming phase, uint defaultBitrate, BitTimingLimits limits)
    {
        if (phase.Segments.HasValue) return phase.Segments.Value;
        var samplePoint = (phase.SamplePointPermille ?? 800) / 1000.0;
        return BitTimingSolver.FromSamplePoint(ClockMHz, phase.Bitrate ?? defaultBitrate, samplePoint, limits);
    }

    /// <summary>
    /// Hardware filters; the device accepts no frames without one. Values are limited to the ID width (11 or 29
    /// bits), so e.g. a mask of -1 compares all ID bits.
    /// </summary>
    internal static IReadOnlyList<string> FiltersJson(IList<IFilterRule> rules)
    {
        static string Json(bool extended, bool range, uint f1, uint f2) => string.Format(CultureInfo.InvariantCulture,
            "{{\"is_extended\":{0},\"is_range\":{1},\"f1\":{2},\"f2\":{3}}}",
            extended ? "true" : "false", range ? "true" : "false", f1, f2);
        static uint IdBits(CanFilterIDType type) => type == CanFilterIDType.Extend ? 0x1FFFFFFFu : 0x7FFu;

        if (rules.Count == 0) return [Json(false, false, 0, 0), Json(true, false, 0, 0)];
        return rules.Select(rule => rule switch
        {
            FilterRule.Mask m => Json(m.FilterIdType == CanFilterIDType.Extend, false,
                m.AccCode & IdBits(m.FilterIdType), m.AccMask & IdBits(m.FilterIdType)),
            FilterRule.Range r => Json(r.FilterIdType == CanFilterIDType.Extend, true,
                Math.Min(r.From, IdBits(r.FilterIdType)), Math.Min(r.To, IdBits(r.FilterIdType))),
            _ => throw new CanBusConfigurationException($"Unsupported filter rule {rule.GetType().Name}.")
        }).ToArray();
    }

    internal int Send(IEnumerable<CanFrame> frames)
    {
        ThrowIfDisposed();
        if (Options.WorkMode == ChannelWorkMode.ListenOnly)
            throw new InvalidOperationException("CANsub bus is open in listen-only mode; frames cannot be sent.");
        var payload = new List<byte>(CanSubProtocol.MaxBatchSize + 80);
        var sent = 0;
        var batched = 0;
        foreach (var frame in frames)
        {
            if (frame.FrameKind == CanFrameType.CanFd && Options.ProtocolMode != CanProtocolMode.CanFd)
                throw new InvalidOperationException("CANsub bus is not open in CAN FD mode; CAN FD frames cannot be sent.");
            CanSubProtocol.AppendFrame(payload, frame);
            batched++;
            if (payload.Count >= CanSubProtocol.MaxBatchSize)
            {
                Write(payload);
                sent += batched;
                batched = 0;
            }
        }
        if (batched > 0)
        {
            Write(payload);
            sent += batched;
        }
        return sent;
    }

    private void Write(List<byte> payload)
    {
        var data = CanSubProtocol.Encode(payload);
        payload.Clear();
        _sendLock.Wait();
        try
        {
            _connection.SendAsync(data, CancellationToken.None).ConfigureAwait(false).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException)
        {
            throw new CanBusException(CanKitErrorCode.TransportOperationFailed,
                $"CANsub transmit failed: {ex.Message}", innerException: ex);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[16 * 1024];
        var decoder = new CanSubProtocol.Decoder();
        var records = new List<CanSubRecord>();
        try
        {
            while (true)
            {
                var result = await _connection.ReceiveAsync(new ArraySegment<byte>(buffer)).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (!_closing) throw new WebSocketException("The CANsub closed the channel.");
                    return;
                }
                decoder.Decode(new ArraySegment<byte>(buffer, 0, result.Count), records);
                foreach (var record in records) Deliver(record);
                records.Clear();
            }
        }
        catch (Exception ex) when (!_closing)
        {
            _exceptions.Report(ex, CanExceptionSource.BackgroundLoop, CanExceptionSeverity.Fault,
                "CANsub receive loop failed.");
        }
        catch
        {
            // closing
        }
    }

    private void Deliver(CanSubRecord record)
    {
        if (record.ErrorType is { } errorType)
        {
            RaiseError(record, errorType);
            return;
        }
        if (record.Tx && Options.WorkMode != ChannelWorkMode.Echo) return;
        var frame = record.Fd
            ? CanFrame.Fd(record.Id, record.Data, BRS: record.RtrOrBrs, ESI: record.Esi, isExtendedFrame: record.Extended)
            : CanFrame.Classic(record.Id, record.Data, isExtendedFrame: record.Extended, isRemoteFrame: record.RtrOrBrs);
        if (_softwareFilter is not null && !_softwareFilter(frame)) return;

        var data = new CanReceiveData(frame)
        {
            ReceiveTimestamp = TimeSpan.FromTicks((long)record.TimestampUs * 10),
            IsEcho = record.Tx
        };
#pragma warning disable CS0618 // FrameReceived is kept for existing subscribers
        try { Volatile.Read(ref FrameReceived)?.Invoke(this, data); }
        catch (Exception e)
        {
            _exceptions.Report(e, CanExceptionSource.SubscriberCallback, _exceptionPolicy.SubscriberCallbackSeverity,
                "CANsub FrameReceived handler threw an exception.");
        }
#pragma warning restore CS0618
        try { Volatile.Read(ref FrameObserved)?.Invoke(this, new CanReceiveDataView(data)); }
        catch (Exception e)
        {
            _exceptions.Report(e, CanExceptionSource.SubscriberCallback, _exceptionPolicy.SubscriberCallbackSeverity,
                "CANsub FrameObserved handler threw an exception.");
        }
        lock (_rxGate)
        {
            if (!_disposed) _asyncRx.Publish(data);
        }
    }

    private void RaiseError(CanSubRecord record, int errorType)
    {
        var (type, violation, location) = errorType switch
        {
            0 => (FrameErrorType.ProtocolViolation, CanProtocolViolationType.Bit, FrameErrorLocation.Unspecified),
            1 => (FrameErrorType.AckError, CanProtocolViolationType.None, FrameErrorLocation.AckSlot),
            2 => (FrameErrorType.ProtocolViolation, CanProtocolViolationType.Form, FrameErrorLocation.Unspecified),
            3 => (FrameErrorType.ProtocolViolation, CanProtocolViolationType.Stuff, FrameErrorLocation.Unspecified),
            4 => (FrameErrorType.ProtocolViolation, CanProtocolViolationType.Unknown, FrameErrorLocation.CRCSequence),
            _ => (FrameErrorType.Unknown, CanProtocolViolationType.Unknown, FrameErrorLocation.Unspecified)
        };
        var info = new DefaultCanErrorInfo(type, CanControllerStatus.None, violation, location,
            CanTransceiverStatus.Unspecified, DateTime.Now, (uint)errorType,
            TimeSpan.FromTicks((long)record.TimestampUs * 10), FrameDirection.Unknown, null, null, null);
        try { Volatile.Read(ref _errorOccurred)?.Invoke(this, info); }
        catch (Exception e)
        {
            _exceptions.Report(e, CanExceptionSource.SubscriberCallback, _exceptionPolicy.SubscriberCallbackSeverity,
                "CANsub ErrorFrameReceived handler threw an exception.");
        }
    }

    private string ChannelStatus()
    {
        ThrowIfDisposed();
        try
        {
            return _connection.Get($"can/{Options.ChannelIndex}");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            throw new CanBusException(CanKitErrorCode.TransportOperationFailed,
                $"CANsub status request failed: {ex.Message}", innerException: ex);
        }
    }

    /// <summary>Controller state. Reads the channel status from the device (blocking HTTPS request, up to 3 s).</summary>
    public BusState BusState => CanSubConnection.JsonString(ChannelStatus(), "state") switch
    {
        "error_active" => BusState.ErrActive,
        "error_warning" => BusState.ErrWarning,
        "error_passive" => BusState.ErrPassive,
        "bus_off" => BusState.BusOff,
        "stopped" => BusState.None,
        _ => BusState.Unknown
    };

    /// <summary>Error counters. Reads the channel status from the device (blocking HTTPS request, up to 3 s).</summary>
    public CanErrorCounters ErrorCounters()
    {
        var status = ChannelStatus();
        return new CanErrorCounters
        {
            TransmitErrorCounter = (int)(CanSubConnection.JsonNumber(status, "tx_error_count") ?? 0),
            ReceiveErrorCounter = (int)(CanSubConnection.JsonNumber(status, "rx_error_count") ?? 0)
        };
    }

    /// <summary>
    /// Bus load in whole percent (0-100), as reported by the device. Reads the channel status from the device
    /// (blocking HTTPS request, up to 3 s).
    /// </summary>
    public float BusUsage() => CanSubConnection.JsonNumber(ChannelStatus(), "bus_load") ?? 0;

    public CanSubBusRtConfigurator Options { get; }

    IBusRTOptionsConfigurator ICanBus.Options => Options;

    public BusNativeHandle NativeHandle { get; } = default;

    public void AttachOwner(IDisposable owner) => _owner = owner;

    public void Reset() => ClearBuffer();

    public void ClearBuffer()
    {
        ThrowIfDisposed();
        _asyncRx.Clear();
    }

    public int Transmit(IEnumerable<CanFrame> frames, int timeOut = 0) => _transceiver.Transmit(this, frames);

    public int Transmit(ReadOnlySpan<CanFrame> frames, int timeOut = 0) => _transceiver.Transmit(this, frames);

    public int Transmit(CanFrame[] frames, int timeOut = 0) => Transmit(frames.AsSpan(), timeOut);

    public int Transmit(ArraySegment<CanFrame> frames, int timeOut = 0) => Transmit(frames.AsSpan(), timeOut);

    public int Transmit(in CanFrame frame) => _transceiver.Transmit(this, frame);

    public Task<int> TransmitAsync(IEnumerable<CanFrame> frames, int timeOut = 0,
        CancellationToken cancellationToken = default) => Task.Run(() => Transmit(frames, timeOut), cancellationToken);

    public Task<int> TransmitAsync(CanFrame frame, CancellationToken cancellationToken = default)
        => Task.Run(() => Transmit(frame), cancellationToken);

    public IPeriodicTx TransmitPeriodic(CanFrame frame, PeriodicTxOptions options)
    {
        ThrowIfDisposed();
        if ((Options.EnabledSoftwareFallback & CanFeature.CyclicTx) == 0)
            throw new CanFeatureNotSupportedException(CanFeature.CyclicTx, Options.Features);
        return SoftwarePeriodicTx.Start(this, frame, options);
    }

    public IEnumerable<CanReceiveData> Receive(int count = 1, int timeOut = 0)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        return ReceiveAsync(count, timeOut).GetAwaiter().GetResult();
    }

    public async Task<IReadOnlyList<CanReceiveData>> ReceiveAsync(int count = 1, int timeOut = 0,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        return await _asyncRx.ReceiveBatchAsync(count, timeOut, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<CanReceiveData> GetFramesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await foreach (var item in _asyncRx.ReadAllAsync(cancellationToken))
        {
            yield return item;
        }
    }

    [Obsolete("This event will be deprecated in a future version. Use FrameObserved instead.")]
    public event EventHandler<CanReceiveData>? FrameReceived;

    public event EventHandler<CanReceiveDataView>? FrameObserved;

    public event EventHandler<ICanErrorInfo>? ErrorFrameReceived
    {
        add
        {
            if (!Options.AllowErrorInfo)
                throw new CanBusConfigurationException("ErrorFrameReceived subscription requires AllowErrorInfo=true in options.");
            lock (_evtGate) _errorOccurred += value;
        }
        remove
        {
            lock (_evtGate) _errorOccurred -= value;
        }
    }

    public event EventHandler<Exception>? BackgroundExceptionOccurred;

    public event EventHandler<Exception>? FaultOccurred;

    /// <summary>
    /// Closes the channel: the device transmits the frames it has queued and confirms. If that takes longer than
    /// three seconds, the device is asked to discard them. A transmit that is blocked because the device queue is
    /// full (e.g. no ACK on the bus) is ended the same way, or by closing the connection if it stays blocked.
    /// Do not call it from a <see cref="FrameObserved"/> or <see cref="FrameReceived"/> handler: it waits for the
    /// receive loop that runs the handler, which stalls the close by up to two such timeouts.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _closing = true;
        try
        {
            var locked = _sendLock.Wait(CloseTimeout);
            if (!locked)
            {
                // A transmit is blocked: the device queue is full. Discarding it lets the device read again.
                _connection.AbortQueued();
                locked = _sendLock.Wait(CloseTimeout);
            }
            if (locked)
            {
                try
                {
                    _connection.CloseOutputAsync().Wait(CloseTimeout);
                }
                catch { /* the connection is already gone */ }
                finally
                {
                    _sendLock.Release();
                }
                if (!_receiveLoop.Wait(CloseTimeout))
                {
                    _connection.AbortQueued();
                    _receiveLoop.Wait(CloseTimeout);
                }
            }
            else
            {
                _connection.Abort();
                _receiveLoop.Wait(CloseTimeout);
            }
        }
        catch { /* best effort */ }
        finally
        {
            lock (_rxGate)
            {
                _disposed = true;
            }
            _connection.Dispose();
            _asyncRx.Complete();
            _asyncRx.Clear();
            _owner?.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
    }
}
