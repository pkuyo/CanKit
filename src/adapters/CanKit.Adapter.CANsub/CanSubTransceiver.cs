using System;
using System.Collections.Generic;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;

namespace CanKit.Adapter.CANsub;

internal sealed class CanSubTransceiver : ITransceiver
{
    public int Transmit(ICanBus<IBusRTOptionsConfigurator> bus, IEnumerable<CanFrame> frames)
        => bus is CanSubBus cansub ? cansub.Send(frames, 0) : 0;

    public int Transmit(ICanBus<IBusRTOptionsConfigurator> bus, ReadOnlySpan<CanFrame> frames)
        => bus is CanSubBus cansub ? cansub.Send(frames.ToArray(), 0) : 0;

    public int Transmit(ICanBus<IBusRTOptionsConfigurator> bus, in CanFrame frame)
        => bus is CanSubBus cansub ? cansub.Send([frame], 0) : 0;

    [Obsolete("CanSubBus receives into its own queue.")]
    public IEnumerable<CanReceiveData> Receive(ICanBus<IBusRTOptionsConfigurator> bus, int count = 1, int timeOut = 0)
        => throw new InvalidOperationException();
}
