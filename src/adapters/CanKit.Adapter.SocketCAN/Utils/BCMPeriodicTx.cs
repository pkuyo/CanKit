using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI.Common;
using CanKit.Adapter.SocketCAN.Diagnostics;
using CanKit.Adapter.SocketCAN.Native;
using CanKit.Adapter.SocketCAN.Definitions;
using CanKit.Core.Definitions;
using CanKit.Core.Diagnostics;
using CanKit.Core.Exceptions;

namespace CanKit.Adapter.SocketCAN.Utils;


public sealed class BCMPeriodicTx : IPeriodicTx
{

    private readonly object _evtGate = new();
    private readonly object _socketGate = new();
    private EventHandler? _completed;

    private SocketCanBusRtConfigurator _configurator;
    // Pre-initialize handles to invalid so a ctor failure path can safely
    // Dispose() them regardless of how far initialization progressed.
    private FileDescriptorHandle _fd = new();
    private FileDescriptorHandle _cancelFd = new();
    private FileDescriptorHandle _epfd = new();
    private Libc.epoll_event[] _events = new Libc.epoll_event[4];

    // Owned copy of the caller's frame. We must not keep a reference to the
    // caller's memory owner: the BCM socket keeps re-emitting this payload for
    // the lifetime of the timer, whereas the caller may dispose their own owner
    // as soon as TransmitPeriodic returns. We rent a private buffer via the
    // bus's IBufferAllocator and dispose it on Update (replace)/Stop/Dispose.
    private CanFrame _frame;

    // Last observed remaining count from a TX_READ round-trip. Serves as a
    // best-effort fallback whenever the kernel does not reply in time or
    // replies with an unexpected opcode, so callers never observe a spurious
    // EAGAIN throw from a healthy periodic transmission.
    private int _lastKnownCount;

    private CancellationTokenSource? _readCts;
    private Task? _readTask;

    public BCMPeriodicTx(
        ICanBus bus,
        CanFrame frame,
        PeriodicTxOptions options,
        SocketCanBusRtConfigurator configurator)
    {
        _configurator = configurator;

        // Track construction success so we can dispose any partially-acquired
        // native resources (sockets, eventfd, duplicated frame) on failure.
        // Without this, an exception after the frame copy — e.g. an errno
        // throw from write(TX_SETUP) — would leak the rented copy and the FDs,
        // since a ctor that throws does not run the caller's Dispose.
        var success = false;
        try
        {
            _fd = Libc.socket(Libc.AF_CAN, Libc.SOCK_DGRAM, Libc.CAN_BCM);
            if (_fd.IsInvalid)
                Libc.ThrowErrno("socket(AF_CAN, SOCK_DGRAM, CAN_BCM)", "Failed to create BCM socket");

            var addr = new Libc.sockaddr_can { can_family = (ushort)Libc.AF_CAN, can_ifindex = configurator.ChannelIndex };
            var saSize = Marshal.SizeOf<Libc.sockaddr_can>();
            if (Libc.connect(_fd, ref addr, (uint)saSize) < 0)
                Libc.ThrowErrno("connect(SOCKADDR_CAN)", $"Failed to connect BCM socket to '{configurator.ChannelIndex}'");
            TrySetNonBlocking(_fd);

            _cancelFd = Libc.eventfd(0, Libc.EFD_CLOEXEC | Libc.EFD_NONBLOCK);
            if (_cancelFd.IsInvalid)
                Libc.ThrowErrno("eventfd", "Failed to create cancel eventfd");

            if (frame.FrameKind is CanFrameType.Can20 && configurator.ProtocolMode != CanProtocolMode.Can20)
                throw new CanFeatureNotSupportedException(CanFeature.CanClassic, configurator.Features);
            if (frame.FrameKind is CanFrameType.CanFd && configurator.ProtocolMode != CanProtocolMode.CanFd)
                throw new CanFeatureNotSupportedException(CanFeature.CanFd, configurator.Features);


            var period = options.Period <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : options.Period;
            var ival1 = (options.Repeat > 0) ? period : TimeSpan.Zero; // repeat config times and stop
            var ival2 = (options.Repeat < 0) ? period : TimeSpan.Zero; // immediately enter ival2 infinite inf loop

            // STARTTIMER makes the kernel send one frame right away, whatever the count is.
            // Repeat = 0 sends nothing, so it only registers the job, without a timer;
            // Update(repeatCount: n) can start it later.
            var timerFlags = options.Repeat == 0 ? Libc.SETTIMER : Libc.SETTIMER | Libc.STARTTIMER;

            var head = new Libc.bcm_msg_head
            {
                opcode = Libc.TX_SETUP,
                flags = timerFlags | Libc.TX_COUNTEVT
                        | (frame.FrameKind is CanFrameType.CanFd ? Libc.CAN_FD_FRAME : 0u),
                count = (options.Repeat < 0) ? 0u : (uint)options.Repeat,
                ival1 = SocketCanUtils.ToTimeval(ival1),
                ival2 = SocketCanUtils.ToTimeval(ival2),
                can_id = frame.ToCanID(),
                nframes = 1
            };

            _frame = DuplicateFrame(frame, configurator.BufferAllocator);
            RepeatCount = options.Repeat;
            Period = period;
            // IPeriodicTx contract: RemainingCount == -1 signals infinite. The
            // BCM kernel uses count==0 for infinite jobs, so we cannot round-
            // trip that value through _lastKnownCount without losing the
            // infinite distinction (see RemainingCount getter and Update).
            _lastKnownCount = RepeatCount < 0 ? -1 : RepeatCount;

            var headSize = Libc.BcmWireHeaderSize;
            var frameSize = (_frame.FrameKind is CanFrameType.CanFd) ? Marshal.SizeOf<Libc.canfd_frame>() : Marshal.SizeOf<Libc.can_frame>();

            unsafe
            {
                var buf = stackalloc byte[headSize + frameSize];
                new Span<byte>(buf, headSize + frameSize).Clear();

                if (_frame.FrameKind is CanFrameType.Can20)
                {
                    var fr = _frame.ToCanFrame();
                    Unsafe.CopyBlockUnaligned(buf + headSize, &fr, (uint)frameSize);
                }
                else if (_frame.FrameKind is CanFrameType.CanFd)
                {
                    var fr = _frame.ToCanFdFrame();
                    Unsafe.CopyBlockUnaligned(buf + headSize, &fr, (uint)frameSize);
                }
                else
                {
                    throw new NotSupportedException("protocol mode not supported");
                }

                Unsafe.CopyBlockUnaligned(buf, &head, (uint)Libc.BcmManagedHeaderSize);
                var wrote = Libc.write(_fd, buf, (nuint)(headSize + frameSize));
                if (wrote != headSize + frameSize)
                    Libc.ThrowErrno("write(BCM TX_SETUP)", "Failed to setup BCM periodic transmission");
            }

            success = true;
        }
        finally
        {
            if (!success)
            {
                // _frame is a struct; if we threw before the copy assignment it
                // stays default(CanFrame) with a null _memoryOwner, so Dispose
                // is a no-op. Afterwards, this releases the rental we took
                // from the bus allocator.
                try { _frame.Dispose(); } catch { /* allocator-tolerant */ }
                _fd.Dispose();
                _cancelFd.Dispose();
                _epfd.Dispose();
            }
        }
    }

    public void Update(CanFrame? frame = null, TimeSpan? period = null, int? repeatCount = null)
    {
        if (_fd.IsInvalid) throw new CanBusDisposedException();

        if (period is not null)
            Period = period.Value <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : period.Value;

        int newCount;
        if (repeatCount is not null)
        {
            RepeatCount = repeatCount.Value;
            newCount = RepeatCount;
            // Keep the cached remaining-count in sync with what we just
            // programmed into the kernel. Without this, a subsequent
            // RemainingCount call before TX_STATUS arrives (or on a fallback
            // path) would return a stale value from before the reprogramming.
            // Follow the IPeriodicTx contract: -1 signals infinite, never 0.
            _lastKnownCount = RepeatCount < 0 ? -1 : RepeatCount;
        }
        else
        {
            newCount = RemainingCount;
        }
        if (frame is not null)
        {
            // TX-lease: rent an independent copy backed by our allocator, then
            // dispose the previously-owned copy. The caller keeps ownership of
            // the frame they passed in.
            var newOwned = DuplicateFrame(frame.Value, _configurator.BufferAllocator);
            var previous = _frame;
            _frame = newOwned;
            try { previous.Dispose(); } catch { /* ignore double-dispose from custom allocators */ }
        }

        var flags = Libc.TX_COUNTEVT;
        if (period is not null || repeatCount is not null) flags |= Libc.SETTIMER;
        // STARTTIMER makes the kernel send one frame right away, whatever the count is, so a
        // zero count must not start the timer. SETTIMER with both intervals zero stops a timer
        // that is still running.
        if (repeatCount is not null && RepeatCount != 0) flags |= Libc.STARTTIMER;
        if (_frame.FrameKind is CanFrameType.CanFd)
            flags |= Libc.CAN_FD_FRAME;

        var head = new Libc.bcm_msg_head
        {
            opcode = Libc.TX_SETUP,
            flags = flags,
            count = (RepeatCount < 0) ? 0u : (uint)newCount,
            ival1 = SocketCanUtils.ToTimeval((RepeatCount > 0) ? Period : TimeSpan.Zero), // repeat config times and stop
            ival2 = SocketCanUtils.ToTimeval((RepeatCount < 0) ? Period : TimeSpan.Zero), // immediately enter ival2 for infinite loop
            can_id = _frame.ToCanID(),
            nframes = 1
        };

        var headSize = Libc.BcmWireHeaderSize;
        var frameSize = _frame.FrameKind is CanFrameType.CanFd
            ? Marshal.SizeOf<Libc.canfd_frame>()
            : Marshal.SizeOf<Libc.can_frame>();
        var bufSize = headSize + frameSize;

        unsafe
        {
            var buf = stackalloc byte[bufSize];
            new Span<byte>(buf, bufSize).Clear();

            if (_frame.FrameKind is CanFrameType.Can20)
            {
                var fr = _frame.ToCanFrame();
                Unsafe.CopyBlockUnaligned(buf + headSize, &fr, (uint)frameSize);
            }
            else if (_frame.FrameKind is CanFrameType.CanFd)
            {
                var fr = _frame.ToCanFdFrame();
                Unsafe.CopyBlockUnaligned(buf + headSize, &fr, (uint)frameSize);
            }
            else
            {
                throw new NotSupportedException("protocol mode not supported");
            }

            Unsafe.CopyBlockUnaligned(buf, &head, (uint)Libc.BcmManagedHeaderSize);
            nint wrote;
            lock (_socketGate)
                wrote = Libc.write(_fd, buf, (nuint)bufSize);
            if (wrote != bufSize)
                Libc.ThrowErrno("write(BCM TX_SETUP)", "Failed to update BCM periodic transmission");
        }
        EnsureMonitorIfNeeded();
    }

    public int RemainingCount
    {
        get
        {
            if (_fd.IsInvalid) throw new CanBusDisposedException();

            // The kernel replies to TX_READ asynchronously by enqueuing a TX_STATUS
            // message onto the same BCM socket that owns the TX operation. Because
            // the socket is non-blocking, a naive read() right after write() races
            // the kernel and returns EAGAIN, which the previous implementation
            // surfaced as an unconditional ThrowErrno. We now:
            //   1. Try a non-blocking read first (works when the reply is already
            //      in the socket queue).
            //   2. On EAGAIN, poll with a short timeout and retry.
            //   3. Cap retries to bound total wait; skip stray non-TX_STATUS
            //      messages and fall back to the last known count on
            //      unrecoverable failures rather than raising to the caller.
            const int PollTimeoutMs = 100;
            const int MaxAttempts = 5;

            Libc.bcm_msg_head head = new Libc.bcm_msg_head
            {
                opcode = Libc.TX_READ,
                flags = _frame.FrameKind is CanFrameType.CanFd ? Libc.CAN_FD_FRAME : 0u,
                can_id = _frame.ToCanID(),
                nframes = 0
            };

            unsafe
            {
                lock (_socketGate)
                {
                    var headSize = Libc.BcmWireHeaderSize;
                    var buf = stackalloc byte[headSize];
                    new Span<byte>(buf, headSize).Clear();
                    Unsafe.CopyBlockUnaligned(buf, &head, (uint)Libc.BcmManagedHeaderSize);
                    if (Libc.write(_fd, buf, (nuint)headSize) < 0)
                        return _lastKnownCount;

                    int fdInt = _fd.DangerousGetHandle().ToInt32();

                    for (int attempt = 0; attempt < MaxAttempts; attempt++)
                    {
                        var n = Libc.read(_fd, buf, (nuint)headSize);
                        if (n < 0)
                        {
                            var errno = Libc.Errno();
                            if (errno == Libc.EAGAIN)
                            {
                                var pfd = new Libc.pollfd
                                {
                                    fd = fdInt,
                                    events = Libc.POLLIN,
                                    revents = 0
                                };
                                int pr = Libc.poll(ref pfd, 1u, PollTimeoutMs);
                                if (pr < 0)
                                {
                                    var perrno = Libc.Errno();
                                    if (perrno == Libc.EINTR) continue;
                                    return _lastKnownCount;
                                }
                                if (pr == 0) continue;
                                if ((pfd.revents & Libc.POLLIN) == 0)
                                    return _lastKnownCount;
                                continue;
                            }
                            if (errno == Libc.EINTR) continue;
                            return _lastKnownCount;
                        }

                        if (n != headSize) continue;
                        var response = Unsafe.ReadUnaligned<Libc.bcm_msg_head>(buf);
                        if (response.opcode == Libc.TX_EXPIRED)
                        {
                            try { _completed?.Invoke(this, EventArgs.Empty); } catch { /* ignore */ }
                            continue;
                        }
                        if (response.opcode != Libc.TX_STATUS) continue;

                        // BCM kernel encodes an infinite job's remaining count as
                        // 0. The IPeriodicTx contract instead reserves -1 for
                        // infinite (0 means "finite job that has finished"), so
                        // remap the value based on the configured RepeatCount.
                        if (RepeatCount < 0 && response.count == 0)
                            _lastKnownCount = -1;
                        else
                            _lastKnownCount = (int)response.count;
                        return _lastKnownCount;
                    }

                    return _lastKnownCount;
                }
            }
        }
    }

    public void Stop()
    {
        if (_fd.IsInvalid) return;

        try
        {
            var head = new Libc.bcm_msg_head
            {
                opcode = Libc.TX_DELETE,
                flags = _frame.FrameKind is CanFrameType.CanFd ? Libc.CAN_FD_FRAME : 0u,
                count = 0,
                ival1 = default,
                ival2 = default,
                can_id = _frame.ToCanID(),
                nframes = 0
            };
            var size = Libc.BcmWireHeaderSize;
            unsafe
            {
                var buf = stackalloc byte[size];
                new Span<byte>(buf, size).Clear();
                Unsafe.CopyBlockUnaligned(buf, &head, (uint)Libc.BcmManagedHeaderSize);
                nint wrote;
                lock (_socketGate)
                    wrote = Libc.write(_fd, buf, (nuint)size);
                if (wrote != size)
                    Libc.ThrowErrno("write(BCM TX_DELETE)", "Failed to delete BCM periodic transmission");
            }
        }
        catch
        {
            // ignore errors on stop
        }
        finally
        {
            StopMonitor(true);
            _fd.Dispose();
            _cancelFd.Dispose();
            _epfd.Dispose();
            try { _frame.Dispose(); } catch { /* built-in allocators tolerate redundant disposal */ }
        }
    }

    public void Dispose() => Stop();

    public TimeSpan Period { get; private set; }
    public int RepeatCount { get; private set; }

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
            if (RepeatCount < 0)
            {
                CanKitLogger.LogWarning("The Completed event will never be raised in infinite repeat mode (RepeatCount < 0). " +
                                        "Set RepeatCount to a non-negative value to enable completion notifications.");
            }
            lock (_evtGate)
            {
                var wasEmpty = _completed is null;
                _completed += value;
                if (wasEmpty)
                {
                    StartMonitor();
                }
            }
        }
        remove
        {
            lock (_evtGate)
            {
                _completed -= value;
                if (_completed is null)
                {
                    StopMonitor();
                }
            }
        }
    }


    private void StartMonitor()
    {
        if (_fd.IsInvalid || _readTask is { IsCompleted: false }) return;
        if (RepeatCount < 0) return;
        EnsureEpoll();

        _readCts = new CancellationTokenSource();
        var token = _readCts.Token;
        _readTask = Task.Factory.StartNew(() => ReadLoop(token),
                                          token,
                                          TaskCreationOptions.LongRunning,
                                          TaskScheduler.Default);
    }

    private void EnsureMonitorIfNeeded()
    {
        if (_completed is null) return;
        if (_fd.IsInvalid) return;
        if (RepeatCount < 0) return; // infinite => no completion
        if (_readTask is { IsCompleted: false }) return;
        StartMonitor();
    }

    private void StopMonitor(bool disposing = false)
    {
        try
        {
            lock (_evtGate)
            {
                _readCts?.Cancel();
                if (!_cancelFd.IsInvalid)
                {
                    unsafe
                    {
                        ulong one = 1;
                        _ = Libc.write(_cancelFd, &one, (nuint)sizeof(ulong));
                    }
                }
            }

            _readTask?.Wait(200);
        }
        catch { /* ignore */ }
        finally
        {
            _readTask = null;
            _readCts?.Dispose();
            _readCts = null;
            if (disposing)
                _epfd.Dispose();
        }
    }

    private void EnsureEpoll()
    {
        if (!_epfd.IsInvalid) return;

        _epfd = Libc.epoll_create1(Libc.EPOLL_CLOEXEC);
        if (_epfd.IsInvalid)
            Libc.ThrowErrno("epoll_create1", "Failed to create epoll");


        var ev1 = new Libc.epoll_event
        {
            events = Libc.EPOLLIN | Libc.EPOLLERR,
            data = (ulong)_fd.DangerousGetHandle().ToInt64()
        };
        if (Libc.epoll_ctl(_epfd, Libc.EPOLL_CTL_ADD, _fd, ref ev1) < 0)
            Libc.ThrowErrno("epoll_ctl(ADD)", "Failed to add BCM fd to epoll");

        var ev2 = new Libc.epoll_event
        {
            events = Libc.EPOLLIN,
            data = (ulong)_cancelFd.DangerousGetHandle().ToInt64()
        };
        if (Libc.epoll_ctl(_epfd, Libc.EPOLL_CTL_ADD, _cancelFd, ref ev2) < 0)
            Libc.ThrowErrno("epoll_ctl(ADD)", "Failed to add cancel fd to epoll");
    }



    private unsafe void ReadLoop(CancellationToken token)
    {

        int headSize = Libc.BcmWireHeaderSize;
        var buf = stackalloc byte[headSize];
        while (!token.IsCancellationRequested && !_fd.IsInvalid && !_epfd.IsInvalid)
        {
            int n = Libc.epoll_wait(_epfd, _events, _events.Length, -1);
            if (n < 0)
            {
                var errno = Libc.Errno();
                if (errno == Libc.EINTR)
                    continue;
                throw new SocketCanNativeException("epoll_wait(FD)", "epoll_wait occured an error", (uint)errno);
            }
            if (n == 0)
            {
                continue;
            }

            for (int i = 0; i < n; i++)
            {
                int fd = (int)_events[i].data;

                if (fd == _cancelFd.DangerousGetHandle().ToInt32())
                {
                    ulong tmp;
                    _ = Libc.read(_cancelFd, &tmp, (nuint)sizeof(ulong));
                    return;
                }

                if ((_events[i].events & Libc.EPOLLERR) != 0)
                {
                    Libc.ThrowErrno("epoll_wait(FD)", "epoll receive an error event");
                }

                if ((_events[i].events & Libc.EPOLLIN) != 0)
                {
                    nint r;
                    lock (_socketGate)
                        r = Libc.read(_fd, buf, (nuint)headSize);
                    if (r < 0)
                    {
                        var errno = Libc.Errno();
                        if (errno is Libc.EINTR or Libc.EAGAIN)
                            continue;
                    }

                    if (r < headSize) continue;

                    var head = *(Libc.bcm_msg_head*)buf;

                    if (head.opcode == Libc.TX_EXPIRED)
                    {
                        try
                        {
                            _completed?.Invoke(this, EventArgs.Empty);
                        }
                        catch
                        { /* ignore */ }
                        return;
                    }
                }
            }
        }
    }

    private static void TrySetNonBlocking(FileDescriptorHandle fd)
    {
        try
        {
            int flags = Libc.fcntl(fd, Libc.F_GETFL, 0);
            if (flags >= 0)
                _ = Libc.fcntl(fd, Libc.F_SETFL, flags | Libc.O_NONBLOCK);
        }
        catch { /* ignore */ }
    }

    // Rents a private buffer from the bus allocator and copies the frame into
    // it, so the returned frame's lifetime is fully decoupled from the caller's
    // memory owner. Kind, ID and flags are preserved.
    private static CanFrame DuplicateFrame(CanFrame frame, IBufferAllocator allocator)
    {
        var owner = allocator.Rent(frame.Data.Length);
        frame.Data.Span.CopyTo(owner.Memory.Span);
        var copy = frame.FrameKind is CanFrameType.CanFd
            ? CanFrame.Fd(frame.ID, owner, ownMemory: allocator.FrameNeedDispose)
            : CanFrame.Classic(frame.ID, owner, ownMemory: allocator.FrameNeedDispose);
        return copy with { Flags = frame.Flags };
    }

}
