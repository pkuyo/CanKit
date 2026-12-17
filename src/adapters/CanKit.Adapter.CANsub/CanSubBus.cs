using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Channels;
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
    private static readonly TimeSpan DefaultCloseTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Frames waiting to be sent (as python-can-cansub).</summary>
    internal const int SendQueueCapacity = 1024;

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

    private readonly ICanSubConnection _connection;
    private readonly TimeSpan _closeTimeout;
    private readonly AsyncFramePipe<CanReceiveData> _asyncRx;
    private readonly Channel<byte[]> _sendQueue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(SendQueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Task _sendLoop;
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
    private volatile Exception? _sendError;
    private int _disposeStarted;
    private bool _disposed;

    internal CanSubBus(IBusOptions options, ITransceiver transceiver)
        : this(options, transceiver, static (address, port, channel) => new CanSubConnection(address, port, channel),
            DefaultCloseTimeout)
    {
    }

    /// <summary>
    /// Opens the bus over the connection that <paramref name="connect"/> creates; used to run the bus without a
    /// device. <paramref name="closeTimeout"/> is the wait of each step of <see cref="Dispose"/>.
    /// </summary>
    internal CanSubBus(IBusOptions options, ITransceiver transceiver,
        Func<string, int, int, ICanSubConnection> connect, TimeSpan closeTimeout)
    {
        _closeTimeout = closeTimeout;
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
        // Build the configuration first: an invalid timing or filter is reported as such, before a connection exists.
        var phyJson = PhyJson(Options.ProtocolMode, Options.BitTiming, Options.WorkMode, Options.AllowErrorInfo);
        var filtersJson = FiltersJson(Options.Filter.FilterRules);
        _connection = connect(address, port, channel);
        try
        {
            _connection.Open(phyJson, filtersJson);
        }
        catch (Exception ex)
        {
            _connection.Dispose();
            throw new CanBusException(CanKitErrorCode.ChannelInitializationFailed,
                $"Opening CANsub {address} channel {channel} failed: {ex.Message}", innerException: ex);
        }
        _receiveLoop = Task.Run(ReceiveLoopAsync);
        _sendLoop = Task.Run(SendLoopAsync);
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
    /// Hardware filters; the device accepts no frames without one. Mask values and the end of a range are limited to
    /// the ID width (11 or 29 bits), so e.g. a mask of -1 compares all ID bits. A range that starts above the ID
    /// width matches no ID and is rejected.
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
            FilterRule.Range r when r.From > IdBits(r.FilterIdType) => throw new CanBusConfigurationException(
                $"Filter range 0x{r.From:X}-0x{r.To:X} lies above the {(r.FilterIdType == CanFilterIDType.Extend ? 29 : 11)}-bit ID range."),
            FilterRule.Range r => Json(r.FilterIdType == CanFilterIDType.Extend, true,
                r.From, Math.Min(r.To, IdBits(r.FilterIdType))),
            _ => throw new CanBusConfigurationException($"Unsupported filter rule {rule.GetType().Name}.")
        }).ToArray();
    }

    /// <summary>
    /// Queues frames for the sender. <paramref name="timeOut"/> is how long to wait for queue space in ms:
    /// 0 queues what fits, a negative value waits indefinitely. Returns the number of frames queued.
    /// </summary>
    internal int Send(IEnumerable<CanFrame> frames, int timeOut)
    {
        ThrowIfDisposed();
        if (Options.WorkMode == ChannelWorkMode.ListenOnly)
            throw new InvalidOperationException("CANsub bus is open in listen-only mode; frames cannot be sent.");
        if (_sendError is { } error)
            throw new CanBusException(CanKitErrorCode.TransportOperationFailed,
                $"CANsub transmit failed: {error.Message}", innerException: error);
        // Encode (and validate) the whole batch first, so a rejected frame leaves nothing queued.
        var records = EncodeFrames(frames, Options.ProtocolMode);
        var started = Environment.TickCount;
        var sent = 0;
        foreach (var bytes in records)
        {
            while (!_sendQueue.Writer.TryWrite(bytes))
            {
                var remaining = timeOut < 0 ? Timeout.Infinite : timeOut - unchecked(Environment.TickCount - started);
                if (timeOut >= 0 && remaining <= 0) return sent;
                if (!WaitForQueueSpace(remaining)) return sent;
            }
            sent++;
        }
        return sent;
    }

    /// <summary>Encodes all frames; throws before returning if any of them cannot be sent on this bus.</summary>
    internal static List<byte[]> EncodeFrames(IEnumerable<CanFrame> frames, CanProtocolMode protocol)
    {
        var records = new List<byte[]>();
        var record = new List<byte>(80);
        foreach (var frame in frames)
        {
            if (frame.FrameKind == CanFrameType.CanFd && protocol != CanProtocolMode.CanFd)
                throw new InvalidOperationException("CANsub bus is not open in CAN FD mode; CAN FD frames cannot be sent.");
            record.Clear();
            CanSubProtocol.AppendFrame(record, frame);
            records.Add(record.ToArray());
        }
        return records;
    }

    /// <summary>Waits for queue space; false on timeout. Throws once the bus is closed or the sender failed.</summary>
    private bool WaitForQueueSpace(int timeoutMs)
    {
        using var cts = new CancellationTokenSource();
        if (timeoutMs != Timeout.Infinite) cts.CancelAfter(timeoutMs);
        bool open;
        try
        {
            open = _sendQueue.Writer.WaitToWriteAsync(cts.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            throw new CanBusException(CanKitErrorCode.TransportOperationFailed,
                $"CANsub transmit failed: {ex.Message}", innerException: ex);
        }
        if (!open)
        {
            ThrowIfDisposed();
            throw new CanBusException(CanKitErrorCode.TransportOperationFailed, "CANsub transmit failed: the bus is closing.");
        }
        return true;
    }

    /// <summary>Sends the queued frames, batching what is queued into one WebSocket message.</summary>
    private async Task SendLoopAsync()
    {
        var payload = new List<byte>(CanSubProtocol.MaxBatchSize + 80);
        try
        {
            while (await _sendQueue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (payload.Count < CanSubProtocol.MaxBatchSize && _sendQueue.Reader.TryRead(out var record))
                    payload.AddRange(record);
                var data = CanSubProtocol.Encode(payload);
                payload.Clear();
                await _connection.SendAsync(data, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!_closing)
        {
            _sendError = ex;
            _sendQueue.Writer.TryComplete(ex);
            _exceptions.Report(ex, CanExceptionSource.BackgroundLoop, CanExceptionSeverity.Fault,
                "CANsub transmit failed.");
        }
        catch
        {
            // closing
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

    /// <summary>
    /// Queues the frames for sending. <paramref name="timeOut"/> (ms) is how long to wait for space in the send queue
    /// (1024 frames): 0 queues what fits, a negative value waits indefinitely. Returns the number of frames queued.
    /// </summary>
    public int Transmit(IEnumerable<CanFrame> frames, int timeOut = 0) => Send(frames, timeOut);

    public int Transmit(ReadOnlySpan<CanFrame> frames, int timeOut = 0) => Send(frames.ToArray(), timeOut);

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
    /// Closes the channel. Frames still in the send queue are sent first, then the device transmits the frames it
    /// has queued and confirms. Each step waits up to three seconds: if the device cannot transmit (e.g. no ACK on
    /// the bus), it is asked to discard its queue, and if the connection stays blocked it is closed. The worst case
    /// (device unresponsive at every step) is about 21 seconds.
    /// Do not call it from a <see cref="FrameObserved"/> or <see cref="FrameReceived"/> handler: it waits for the
    /// receive loop that runs the handler.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        _closing = true;
        _sendQueue.Writer.TryComplete();
        try
        {
            var sent = _sendLoop.Wait(_closeTimeout);
            if (!sent)
            {
                // The sender is blocked: the device queue is full. Discarding it lets the device read again.
                _connection.AbortQueued();
                sent = _sendLoop.Wait(_closeTimeout);
            }
            if (sent)
            {
                try
                {
                    _connection.CloseOutputAsync().Wait(_closeTimeout);
                }
                catch { /* the connection is already gone */ }
                if (!_receiveLoop.Wait(_closeTimeout))
                {
                    _connection.AbortQueued();
                    _receiveLoop.Wait(_closeTimeout);
                }
            }
            else
            {
                _connection.Abort();
                _receiveLoop.Wait(_closeTimeout);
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
