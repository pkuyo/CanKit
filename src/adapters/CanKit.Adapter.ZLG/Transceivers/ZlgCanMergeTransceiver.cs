using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Adapter.ZLG.Native;
using CanKit.Adapter.ZLG.Utils;
using CanKit.Core.Definitions;

namespace CanKit.Adapter.ZLG.Transceivers;

public class ZlgCanMergeTransceiver : ITransceiver
{
    public unsafe int Transmit(ICanBus<IBusRTOptionsConfigurator> bus,
        IEnumerable<CanFrame> frames)
    {
        var canBus = (ZlgCanBus)bus;
        var buf = stackalloc ZLGCAN.ZCANDataObj[ZLGCAN.BATCH_COUNT];
        var index = 0;
        var sent = 0;
        foreach (var frame in frames)
        {
            if (index == ZLGCAN.BATCH_COUNT)
            {
                sent += (int)ZLGCAN.ZCAN_TransmitData(canBus.Handle.DeviceHandle, buf, ZLGCAN.BATCH_COUNT);
                index = 0;
            }
            frame.ToZCANObj(canBus, &buf[index]);
            index++;
        }
        return sent + (int)ZLGCAN.ZCAN_TransmitData(canBus.Handle.DeviceHandle, buf, (uint)index);
    }

    public unsafe int Transmit(ICanBus<IBusRTOptionsConfigurator> bus,
        ReadOnlySpan<CanFrame> frames)
    {
        var canBus = (ZlgCanBus)bus;
        var buf = stackalloc ZLGCAN.ZCANDataObj[ZLGCAN.BATCH_COUNT];
        var index = 0;
        var sent = 0;
        foreach (var frame in frames)
        {
            if (index == ZLGCAN.BATCH_COUNT)
            {
                sent += (int)ZLGCAN.ZCAN_TransmitData(canBus.Handle.DeviceHandle, buf, ZLGCAN.BATCH_COUNT);
                index = 0;
            }
            frame.ToZCANObj(canBus, &buf[index]);
            index++;
        }
        return sent + (int)ZLGCAN.ZCAN_TransmitData(canBus.Handle.DeviceHandle, buf, (uint)index);
    }

    public unsafe int Transmit(ICanBus<IBusRTOptionsConfigurator> bus, in CanFrame frame)
    {
        var canBus = (ZlgCanBus)bus;
        var buf = stackalloc ZLGCAN.ZCANDataObj[1];
        frame.ToZCANObj(canBus, &buf[0]);
        return (int)ZLGCAN.ZCAN_TransmitData(canBus.Handle.DeviceHandle, buf, 1);
    }

    public IEnumerable<CanReceiveData> Receive(ICanBus<IBusRTOptionsConfigurator> bus, int count = 1, int timeOut = 0)
    {
        var canBus = (ZlgCanBus)bus;
        var pool = ArrayPool<ZLGCAN.ZCANDataObj>.Shared;
        var buf = pool.Rent(ZLGCAN.BATCH_COUNT);
        try
        {
            var stopWatch = Stopwatch.StartNew();
            while (count > 0)
            {
                // -1 waits forever; an expired budget must not turn into that sentinel.
                var remaining = timeOut < 0
                    ? -1
                    : (int)Math.Max(0L, timeOut - stopWatch.ElapsedMilliseconds);
                var rec = 0;
                rec = (int)ZLGCAN.ZCAN_ReceiveData(canBus.Handle.DeviceHandle, buf,
                    Math.Min(ZLGCAN.BATCH_COUNT, (uint)count), remaining);

                // Nothing arrived within the wait time: return what we have. ZCAN_ReceiveData is
                // device-wide, so the frames this channel counted may already have been taken by
                // another channel; waiting for them here would spin forever.
                if (rec == 0)
                    yield break;

                count -= rec;
                for (int i = 0; i < rec; i++)
                {
                    yield return ZlgUtils.FromZCANData(in buf[i], bus.Options.BufferAllocator);
                }
            }
        }
        finally
        {
            pool.Return(buf);
        }

    }
}
