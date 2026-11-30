using System;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Core;

namespace CanKit.Adapter.CANsub;

public static class CanSub
{
    /// <summary>
    /// Opens a CANsub channel. <paramref name="address"/> is the device hostname or IP address,
    /// <paramref name="channel"/> starts at 1 (CAN1).
    /// </summary>
    public static ICanBus Open(string address, int channel = 1, Action<IBusInitOptionsConfigurator>? configure = null)
        => CanBus.Open($"cansub://{address}/{channel}", configure);
}
