using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Core;

namespace CanKit.Adapter.Ixxat;

public static class Ixxat
{
    /// <summary>Open a zero-based VCI device and CAN controller.</summary>
    public static ICanBus Open(int device, int channel, Action<IBusInitOptionsConfigurator>? configure = null)
        => CanBus.Open($"ixxat://{device}/{channel}", configure);
}
