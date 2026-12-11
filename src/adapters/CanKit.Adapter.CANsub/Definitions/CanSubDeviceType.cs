using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core.Definitions;

namespace CanKit.Adapter.CANsub.Definitions;

public static class CanSubDeviceType
{
    /// <summary>CSS Electronics CANsub.2 / CANsub.4 (REST and WebSocket API).</summary>
    public static readonly DeviceType CANsub = DeviceType.Register("CSS.CANsub");
}
