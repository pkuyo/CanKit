using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI.Factories;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Adapter.CANsub.Definitions;
using CanKit.Core.Definitions;
using CanKit.Core.Registry;

namespace CanKit.Adapter.CANsub;

public sealed class CanSubProvider : ICanModelProvider
{
    public DeviceType DeviceType => CanSubDeviceType.CANsub;

    public CanFeature StaticFeatures => CanFeature.CanClassic | CanFeature.CanFd | CanFeature.MaskFilter |
                                        CanFeature.RangeFilter | CanFeature.CyclicTx | CanFeature.BusUsage |
                                        CanFeature.ListenOnly | CanFeature.Echo | CanFeature.ErrorCounters |
                                        CanFeature.ErrorFrame;

    public ICanFactory Factory => CanRegistry.Registry.Factory("CANsub");

    public (IDeviceOptions, IDeviceInitOptionsConfigurator) GetDeviceOptions()
    {
        var options = new NullDeviceOptions(this);
        var cfg = new NullDeviceInitOptionsConfigurator();
        cfg.Init(options);
        return (options, cfg);
    }

    public (IBusOptions, IBusInitOptionsConfigurator) GetChannelOptions()
    {
        var options = new CanSubBusOptions(this) { ChannelName = "CAN1" };
        var cfg = new CanSubBusInitConfigurator();
        cfg.Init(options);
        return (options, cfg);
    }
}
