using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Adapter.ZLG.Definitions;
using CanKit.Adapter.ZLG.Native;
using CanKit.Adapter.ZLG.Utils;
using CanKit.Core.Definitions;

namespace CanKit.Adapter.ZLG.Transceivers
{
    /// <summary>
    /// Transceiver for a channel opened in CAN FD mode. Such a channel still carries classic
    /// frames: zlgcan sends them with ZCAN_Transmit and queues received ones for ZCAN_Receive,
    /// while FD frames go through ZCAN_TransmitFD / ZCAN_ReceiveFD.
    /// </summary>
    public sealed class ZlgCanFdTransceiver : ITransceiver
    {
        // Longest single driver wait while both receive queues have to be watched.
        private const int ReceiveSliceMs = 10;

        public int Transmit(ICanBus<IBusRTOptionsConfigurator> bus,
            IEnumerable<CanFrame> frames)
        {
            unsafe
            {
                var classic = stackalloc ZLGCAN.ZCAN_Transmit_Data[ZLGCAN.BATCH_COUNT];
                var fd = stackalloc ZLGCAN.ZCAN_TransmitFD_Data[ZLGCAN.BATCH_COUNT];
                var batch = new TxBatch(bus, classic, fd);
                foreach (var f in frames)
                {
                    if (!batch.Add(f))
                        break;
                }
                return batch.Complete();
            }
        }

        public int Transmit(ICanBus<IBusRTOptionsConfigurator> bus,
            ReadOnlySpan<CanFrame> frames)
        {
            unsafe
            {
                var classic = stackalloc ZLGCAN.ZCAN_Transmit_Data[ZLGCAN.BATCH_COUNT];
                var fd = stackalloc ZLGCAN.ZCAN_TransmitFD_Data[ZLGCAN.BATCH_COUNT];
                var batch = new TxBatch(bus, classic, fd);
                foreach (var f in frames)
                {
                    if (!batch.Add(f))
                        break;
                }
                return batch.Complete();
            }
        }

        public int Transmit(ICanBus<IBusRTOptionsConfigurator> bus, in CanFrame frame)
        {
            unsafe
            {
                var handle = ((ZlgCanBus)bus).Handle;
                var echo = bus.Options.WorkMode == ChannelWorkMode.Echo;

                if (frame.FrameKind is CanFrameType.Can20)
                {
                    ZLGCAN.ZCAN_Transmit_Data classic = default;
                    frame.ToTransmitData(bus.Options.TxRetryPolicy, echo, &classic, 0);
                    return (int)ZLGCAN.ZCAN_Transmit(handle, &classic, 1);
                }

                if (frame.FrameKind is not CanFrameType.CanFd)
                {
                    throw new InvalidOperationException(
                        "Zlg Fd transceiver requires a classic CAN or CAN FD frame.");
                }

                ZLGCAN.ZCAN_TransmitFD_Data fd = default;
                frame.ToTransmitFdData(bus.Options.TxRetryPolicy, echo, &fd, 0);
                return (int)ZLGCAN.ZCAN_TransmitFD(handle, &fd, 1);
            }
        }

        /// <summary>
        /// Frames taken off the driver queues but not yet delivered. A transceiver belongs to one
        /// bus, whose poll loop is the only caller of <see cref="Receive"/>.
        /// </summary>
        private readonly ZLGCAN.ZCAN_ReceiveFD_Data[] _fdBuf = new ZLGCAN.ZCAN_ReceiveFD_Data[ZLGCAN.BATCH_COUNT];
        private readonly ZLGCAN.ZCAN_Receive_Data[] _classicBuf = new ZLGCAN.ZCAN_Receive_Data[ZLGCAN.BATCH_COUNT];
        private int _fdHead, _fdCount, _classicHead, _classicCount;

        // Leading staged frames of one kind that may go out without looking at the other queue:
        // that queue was found empty after they had been read, so anything it receives later is newer.
        private int _fdClear, _classicClear;

        private int _clearRequested;

        /// <summary>Number of frames already taken off the driver queues and waiting for delivery.</summary>
        internal int StagedCount => Volatile.Read(ref _clearRequested) != 0
            ? 0
            : Volatile.Read(ref _fdCount) + Volatile.Read(ref _classicCount);

        /// <summary>
        /// Drops the staged frames once the driver buffers were cleared. Safe to call from any
        /// thread: the frames are discarded by the next <see cref="Receive"/> step.
        /// </summary>
        internal void ClearStaged() => Volatile.Write(ref _clearRequested, 1);

        public IEnumerable<CanReceiveData> Receive(ICanBus<IBusRTOptionsConfigurator> bus, int count = 1, int timeOut = 0)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            return ReceiveCore(bus, count, timeOut);
        }

        private IEnumerable<CanReceiveData> ReceiveCore(ICanBus<IBusRTOptionsConfigurator> bus, int count, int timeOut)
        {
            var handle = ((ZlgCanBus)bus).Handle;
            var stopWatch = Stopwatch.StartNew();
            // The two queues can only be waited on one at a time; alternate so that neither
            // kind of frame has to sit out a whole slice of the other.
            var waitOnFd = true;

            while (count > 0)
            {
                if (Interlocked.Exchange(ref _clearRequested, 0) != 0)
                {
                    _fdHead = _fdCount = _fdClear = 0;
                    _classicHead = _classicCount = _classicClear = 0;
                }

                if (_fdCount == 0 && _classicCount == 0)
                {
                    FillFd(handle, 0);
                    FillClassic(handle, 0);
                }

                if (_fdCount == 0 && _classicCount == 0)
                {
                    int wait;
                    if (timeOut < 0)
                    {
                        wait = ReceiveSliceMs;
                    }
                    else
                    {
                        var remaining = timeOut - stopWatch.ElapsedMilliseconds;
                        if (remaining <= 0)
                            yield break;
                        wait = (int)Math.Min(remaining, ReceiveSliceMs);
                    }

                    if (waitOnFd)
                        FillFd(handle, wait);
                    else
                        FillClassic(handle, wait);
                    waitOnFd = !waitOnFd;
                    continue;
                }

                // Hand the frames out in bus order (driver timestamps, microseconds). A frame may
                // only go out once the other queue's next frame is known, or that queue is known
                // to hold nothing older; an exhausted batch is therefore refilled first.
                if (_classicCount == 0 && _fdClear == 0)
                    FillClassic(handle, 0);
                else if (_fdCount == 0 && _classicClear == 0)
                    FillFd(handle, 0);

                var takeFd = _classicCount == 0 ||
                             (_fdCount > 0 && _fdBuf[_fdHead].timestamp <= _classicBuf[_classicHead].timestamp);
                if (takeFd)
                {
                    var item = _fdBuf[_fdHead];
                    _fdHead++;
                    _fdCount--;
                    if (_fdClear > 0) _fdClear--;
                    count--;
                    yield return new CanReceiveData(item.frame.FromReceiveData(bus.Options.BufferAllocator))
                    {
                        ReceiveTimestamp = TimeSpan.FromTicks((long)item.timestamp * 10)
                    };
                }
                else
                {
                    var item = _classicBuf[_classicHead];
                    _classicHead++;
                    _classicCount--;
                    if (_classicClear > 0) _classicClear--;
                    count--;
                    yield return new CanReceiveData(item.frame.FromReceiveData(bus.Options.BufferAllocator))
                    {
                        ReceiveTimestamp = TimeSpan.FromTicks((long)item.timestamp * 10)
                    };
                }
            }
        }

        // Reads the FD queue into the (exhausted) FD batch; an empty read clears the staged
        // classic frames for delivery.
        private void FillFd(ZlgChannelHandle handle, int wait)
        {
            _fdHead = 0;
            _fdCount = (int)ZLGCAN.ZCAN_ReceiveFD(handle, _fdBuf, (uint)_fdBuf.Length, wait);
            _fdClear = 0;
            if (_fdCount == 0)
                _classicClear = _classicCount;
        }

        private void FillClassic(ZlgChannelHandle handle, int wait)
        {
            _classicHead = 0;
            _classicCount = (int)ZLGCAN.ZCAN_Receive(handle, _classicBuf, (uint)_classicBuf.Length, wait);
            _classicClear = 0;
            if (_classicCount == 0)
                _fdClear = _fdCount;
        }

        /// <summary>
        /// Collects consecutive frames of one kind and hands them to the matching native call.
        /// A change of kind flushes first, so frames reach the bus in the order they were given.
        /// </summary>
        private unsafe ref struct TxBatch
        {
            private readonly ICanBus<IBusRTOptionsConfigurator> _bus;
            private readonly ZlgChannelHandle _handle;
            private readonly ZLGCAN.ZCAN_Transmit_Data* _classic;
            private readonly ZLGCAN.ZCAN_TransmitFD_Data* _fd;
            private readonly bool _echo;
            private bool _pendingIsFd;
            private int _pending;
            private int _sent;

            public TxBatch(ICanBus<IBusRTOptionsConfigurator> bus,
                ZLGCAN.ZCAN_Transmit_Data* classic, ZLGCAN.ZCAN_TransmitFD_Data* fd)
            {
                _bus = bus;
                _handle = ((ZlgCanBus)bus).Handle;
                _classic = classic;
                _fd = fd;
                _echo = bus.Options.WorkMode == ChannelWorkMode.Echo;
                _pendingIsFd = false;
                _pending = 0;
                _sent = 0;
            }

            /// <summary>Queues a frame; false once the driver stopped accepting frames.</summary>
            public bool Add(in CanFrame frame)
            {
                var isFd = frame.FrameKind is CanFrameType.CanFd;
                if (!isFd && frame.FrameKind is not CanFrameType.Can20)
                {
                    throw new InvalidOperationException(
                        "Zlg Fd transceiver requires a classic CAN or CAN FD frame.");
                }

                if (_pending > 0 && (_pending == ZLGCAN.BATCH_COUNT || isFd != _pendingIsFd))
                {
                    if (!Flush())
                        return false;
                }

                _pendingIsFd = isFd;
                if (isFd)
                {
                    // The buffer is reused across batches and the converter ORs into flags.
                    _fd[_pending] = default;
                    frame.ToTransmitFdData(_bus.Options.TxRetryPolicy, _echo, _fd, _pending);
                }
                else
                {
                    _classic[_pending] = default;
                    frame.ToTransmitData(_bus.Options.TxRetryPolicy, _echo, _classic, _pending);
                }
                _pending++;
                return true;
            }

            /// <summary>Sends what is still queued and returns the number of frames accepted.</summary>
            public int Complete()
            {
                Flush();
                return _sent;
            }

            private bool Flush()
            {
                if (_pending == 0)
                    return true;
                var re = _pendingIsFd
                    ? ZLGCAN.ZCAN_TransmitFD(_handle, _fd, (uint)_pending)
                    : ZLGCAN.ZCAN_Transmit(_handle, _classic, (uint)_pending);
                var complete = re == (uint)_pending;
                _sent += (int)re;
                _pending = 0;
                return complete;
            }
        }
    }
}
