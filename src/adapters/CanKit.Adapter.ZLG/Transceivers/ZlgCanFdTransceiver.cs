using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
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

        public IEnumerable<CanReceiveData> Receive(ICanBus<IBusRTOptionsConfigurator> bus, int count = 1, int timeOut = 0)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            var handle = ((ZlgCanBus)bus).Handle;
            var fdPool = ArrayPool<ZLGCAN.ZCAN_ReceiveFD_Data>.Shared;
            var classicPool = ArrayPool<ZLGCAN.ZCAN_Receive_Data>.Shared;
            var fdBuf = fdPool.Rent(ZLGCAN.BATCH_COUNT);
            var classicBuf = classicPool.Rent(ZLGCAN.BATCH_COUNT);
            var stopWatch = Stopwatch.StartNew();
            // The two queues can only be waited on one at a time; alternate so that neither
            // kind of frame has to sit out a whole slice of the other.
            var waitOnFd = true;
            try
            {
                while (count > 0)
                {
                    var want = (uint)Math.Min(count, ZLGCAN.BATCH_COUNT);
                    var recFd = (int)ZLGCAN.ZCAN_ReceiveFD(handle, fdBuf, want, 0);
                    var recClassic = (int)ZLGCAN.ZCAN_Receive(handle, classicBuf, want, 0);

                    if (recFd == 0 && recClassic == 0)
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
                            recFd = (int)ZLGCAN.ZCAN_ReceiveFD(handle, fdBuf, want, wait);
                        else
                            recClassic = (int)ZLGCAN.ZCAN_Receive(handle, classicBuf, want, wait);
                        waitOnFd = !waitOnFd;

                        if (recFd == 0 && recClassic == 0)
                            continue;
                    }

                    // Hand the two batches out in bus order (driver timestamps, microseconds).
                    // Frames beyond the requested count were already taken off the driver
                    // queues, so they are delivered as well rather than dropped.
                    int iFd = 0, iClassic = 0;
                    while (iFd < recFd || iClassic < recClassic)
                    {
                        var takeFd = iClassic >= recClassic ||
                                     (iFd < recFd && fdBuf[iFd].timestamp <= classicBuf[iClassic].timestamp);
                        if (takeFd)
                        {
                            yield return new CanReceiveData(fdBuf[iFd].frame.FromReceiveData(bus.Options.BufferAllocator))
                            {
                                ReceiveTimestamp = TimeSpan.FromTicks((long)fdBuf[iFd].timestamp * 10)
                            };
                            iFd++;
                        }
                        else
                        {
                            yield return new CanReceiveData(classicBuf[iClassic].frame.FromReceiveData(bus.Options.BufferAllocator))
                            {
                                ReceiveTimestamp = TimeSpan.FromTicks((long)classicBuf[iClassic].timestamp * 10)
                            };
                            iClassic++;
                        }
                    }
                    count -= recFd + recClassic;
                }
            }
            finally
            {
                fdPool.Return(fdBuf);
                classicPool.Return(classicBuf);
            }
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
