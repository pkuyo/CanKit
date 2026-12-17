using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI;
using CanKit.Abstractions.SPI.Common;
using CanKit.Adapter.Ixxat.Native;
using CanKit.Core.Definitions;
using CanKit.Core.Diagnostics;
using CanKit.Core.Exceptions;
using CanKit.Core.Utils;

namespace CanKit.Adapter.Ixxat;

public sealed class IxxatBus : ICanBus<IxxatBusRtConfigurator>, IOwnership
{
    private readonly VciChannel _channel;
    private readonly AsyncFramePipe<CanReceiveData> _asyncRx;
    private readonly CanExceptionPolicy _exceptionPolicy;
    private readonly CanBusExceptionDispatcher _exceptions;
    private readonly ITransceiver _transceiver;
    private readonly Func<CanFrame, bool> _filter;
    private readonly object _evtGate = new();
    private readonly object _txGate = new();
    private readonly object _rxGate = new();
    private EventHandler<ICanErrorInfo>? _errorOccurred;
    private IDisposable? _owner;
    private volatile bool _disposed;
    private int _generation;
    private ulong _timestampWraps; // Protected by _rxGate along with native FIFO access.

    internal IxxatBus(IxxatBusOptions options, ITransceiver transceiver)
    {
        if (options.DeviceIndex < 0 || options.ChannelIndex < 0)
            throw new CanBusConfigurationException("Ixxat device and channel indices must be non-negative.");
        if (options.InternalResistance || options.TxRetryPolicy != TxRetryPolicy.AlwaysRetry ||
            options.WorkMode is not (ChannelWorkMode.Normal or ChannelWorkMode.ListenOnly or ChannelWorkMode.Echo))
            throw new CanBusConfigurationException("Unsupported Ixxat termination, retry policy or work mode.");

        Options = new IxxatBusRtConfigurator();
        Options.Init(options);
        _transceiver = transceiver;
        _asyncRx = new AsyncFramePipe<CanReceiveData>(
            Options.AsyncBufferCapacity > 0 ? Options.AsyncBufferCapacity : null,
            static data => data.CanFrame.Dispose());
        _exceptionPolicy = options.ExceptionPolicy ?? CanExceptionPolicy.Default;
        _exceptions = new CanBusExceptionDispatcher("Ixxat VCI",
            _exceptionPolicy,
            ex => Volatile.Read(ref BackgroundExceptionOccurred)?.Invoke(this, ex),
            ex => Volatile.Read(ref FaultOccurred)?.Invoke(this, ex),
            () => _asyncRx.Complete(),
            ex => _asyncRx.ExceptionOccured(ex));
        // Rules are alternatives within each group; explicit software rules can only narrow the result.
        var configuredFilter = FilterRule.Build(options.Filter.FilterRules);
        var explicitSoftwareFilter = FilterRule.Build(options.Filter.SoftwareFilterRules);
        _filter = frame => configuredFilter(frame) && explicitSoftwareFilter(frame);
        _channel = new VciChannel(options, new VciTiming(options.BitTiming));
        NativeHandle = new BusNativeHandle(_channel.Handle);
        _ = Task.Factory.StartNew(ReceiveLoop, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal int Send(ReadOnlySpan<CanFrame> frames, int timeOut, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (Options.WorkMode == ChannelWorkMode.ListenOnly)
            throw new InvalidOperationException("Cannot transmit in listen-only mode.");

        foreach (ref readonly var frame in frames)
        {
            if (frame.IsErrorFrame || (frame.FrameKind == CanFrameType.CanFd &&
                (Options.ProtocolMode != CanProtocolMode.CanFd || frame.IsRemoteFrame)))
                throw new InvalidOperationException("Invalid frame for this Ixxat channel.");
        }

        int sent = 0;
        var started = Environment.TickCount;
        foreach (ref readonly var frame in frames)
        {
            var message = VciMessage.Encode(frame, Options.WorkMode == ChannelWorkMode.Echo);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Bound each driver wait so disposal can interrupt an infinite timeout.
                lock (_txGate)
                {
                    ThrowIfDisposed();
                    int remaining = timeOut < 0 ? 20 : Math.Max(0, timeOut - unchecked(Environment.TickCount - started));
                    if (_channel.TryWrite(message, (uint)Math.Min(20, remaining))) break;
                }
                if (timeOut >= 0 && unchecked(Environment.TickCount - started) >= timeOut) return sent;
            }
            sent++;
        }
        return sent;
    }

    private void ReceiveLoop()
    {
        try
        {
            while (!_disposed && !_exceptions.IsFaulted)
            {
                VciMessage message;
                int generation;
                TimeSpan timestamp;
                lock (_rxGate)
                {
                    if (_disposed) return;
                    generation = _generation;
                    if (!_channel.TryRead(out message)) continue;
                    if (message.Type is VciMessage.TimeOverrun or VciMessage.TimeReset)
                    {
                        UpdateTimestampClock(message);
                        continue;
                    }

                    timestamp = TimeSpan.FromTicks((long)(((_timestampWraps << 32) + message.Time) * _channel.TicksPerUnit));
                }
                if (Options.AllowErrorInfo && (message.Type == VciMessage.Error || message.Overflow))
                    RaiseError(message.Type == VciMessage.Error ? message.FirstByte : (byte)0, message.Overflow, timestamp);
                if (message.Type != VciMessage.DataFrame || _disposed) continue;
                var frame = message.Decode(Options.BufferAllocator);
                bool accepted;
                try { accepted = _filter(frame); }
                catch
                {
                    frame.Dispose();
                    throw;
                }
                if (!accepted)
                {
                    frame.Dispose();
                    continue;
                }
                var data = new CanReceiveData(frame)
                {
                    ReceiveTimestamp = timestamp,
                    IsEcho = message.IsEcho
                };
                Deliver(data, generation);
            }
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            _asyncRx.Complete(ex);
            _exceptions.Report(ex, CanExceptionSource.BackgroundLoop, CanExceptionSeverity.Fault,
                "Ixxat receive failed.");
        }
    }

    private void UpdateTimestampClock(VciMessage message)
    {
        if (message.Type == VciMessage.TimeOverrun)
            _timestampWraps += message.Id;
        else if (message.Type == VciMessage.TimeReset)
            _timestampWraps = 0;
    }

    private void RaiseError(byte code, bool overflow, TimeSpan timestamp)
    {
        var (type, violation, location) = code switch
        {
            1 => (FrameErrorType.ProtocolViolation, CanProtocolViolationType.Stuff, FrameErrorLocation.Unspecified),
            2 => (FrameErrorType.ProtocolViolation, CanProtocolViolationType.Form, FrameErrorLocation.Unspecified),
            3 => (FrameErrorType.AckError, CanProtocolViolationType.None, FrameErrorLocation.AckSlot),
            4 => (FrameErrorType.ProtocolViolation, CanProtocolViolationType.Bit, FrameErrorLocation.Unspecified),
            6 => (FrameErrorType.ProtocolViolation, CanProtocolViolationType.Unknown, FrameErrorLocation.CRCSequence),
            0 when overflow => (FrameErrorType.Controller, CanProtocolViolationType.None, FrameErrorLocation.Unspecified),
            _ => (FrameErrorType.Unknown, CanProtocolViolationType.Unknown, FrameErrorLocation.Unspecified)
        };
        var controller = overflow ? CanControllerStatus.RxOverflow : CanControllerStatus.None;
        var info = new DefaultCanErrorInfo(type, controller, violation, location,
            CanTransceiverStatus.Unspecified, DateTime.Now, code, timestamp, FrameDirection.Rx, null, null, null);
        try { Volatile.Read(ref _errorOccurred)?.Invoke(this, info); }
        catch (Exception ex)
        {
            _exceptions.Report(ex, CanExceptionSource.SubscriberCallback, _exceptionPolicy.SubscriberCallbackSeverity,
                "Ixxat ErrorFrameReceived handler threw an exception.");
        }
    }

    private void Deliver(CanReceiveData data, int generation)
    {
#pragma warning disable CS0618 // FrameReceived is kept for existing subscribers
        try { Volatile.Read(ref FrameReceived)?.Invoke(this, data); }
        catch (Exception e)
        {
            _exceptions.Report(e, CanExceptionSource.SubscriberCallback, _exceptionPolicy.SubscriberCallbackSeverity,
                "Ixxat FrameReceived handler threw an exception.");
        }
#pragma warning restore CS0618
        try { Volatile.Read(ref FrameObserved)?.Invoke(this, new CanReceiveDataView(data)); }
        catch (Exception e)
        {
            _exceptions.Report(e, CanExceptionSource.SubscriberCallback, _exceptionPolicy.SubscriberCallbackSeverity,
                "Ixxat FrameObserved handler threw an exception.");
        }
        lock (_rxGate)
        {
            if (!_disposed && generation == _generation)
            {
                _asyncRx.Publish(data);
                return;
            }
        }
        // Not published (cleared or disposed meanwhile): nobody else will release the payload.
        data.CanFrame.Dispose();
    }

    public BusState BusState => BusState.Unknown;
    public float BusUsage() => throw new CanFeatureNotSupportedException(CanFeature.BusUsage, Options.Features);
    public CanErrorCounters ErrorCounters() => throw new CanFeatureNotSupportedException(CanFeature.ErrorCounters, Options.Features);
    public IxxatBusRtConfigurator Options { get; }
    IBusRTOptionsConfigurator ICanBus.Options => Options;
    public BusNativeHandle NativeHandle { get; }

    public void AttachOwner(IDisposable owner) => _owner = owner;
    public void Reset() => Clear(reset: true);
    public void ClearBuffer() => Clear(reset: false);

    private void Clear(bool reset)
    {
        lock (_txGate)
            lock (_rxGate)
            {
                ThrowIfDisposed();
                if (reset) _channel.Reset(UpdateTimestampClock);
                else _channel.Clear(UpdateTimestampClock);
                _generation++;
                _asyncRx.Clear();
            }
    }

    public int Transmit(IEnumerable<CanFrame> frames, int timeOut = 0) => Send(frames as CanFrame[] ?? frames.ToArray(), timeOut);

    public int Transmit(ReadOnlySpan<CanFrame> frames, int timeOut = 0) => Send(frames, timeOut);

    public int Transmit(CanFrame[] frames, int timeOut = 0) => Transmit(frames.AsSpan(), timeOut);

    public int Transmit(ArraySegment<CanFrame> frames, int timeOut = 0) => Transmit(frames.AsSpan(), timeOut);

    public int Transmit(in CanFrame frame) => _transceiver.Transmit(this, frame);

    public Task<int> TransmitAsync(IEnumerable<CanFrame> frames, int timeOut = 0,
        CancellationToken cancellationToken = default) => Task.Run(() => Send(frames as CanFrame[] ?? frames.ToArray(), timeOut, cancellationToken), cancellationToken);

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

    // Never hold either I/O lock across user callbacks. Dispose may run inside FrameObserved.
    public void Dispose()
    {
        lock (_txGate)
        {
            if (_disposed) return;
            _disposed = true;
            lock (_rxGate)
            {
                _asyncRx.Complete();
                _asyncRx.Clear();
                _channel.Dispose();
            }
        }
        _owner?.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(IxxatBus));
    }
}
