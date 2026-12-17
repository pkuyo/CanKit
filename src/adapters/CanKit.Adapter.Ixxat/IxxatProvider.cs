using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI.Factories;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Adapter.Ixxat.Definitions;
using CanKit.Core.Definitions;
using CanKit.Core.Registry;

namespace CanKit.Adapter.Ixxat;

public sealed class IxxatProvider : ICanModelProvider
{
    public DeviceType DeviceType => IxxatDeviceType.Vci4;

    public CanFeature StaticFeatures => CanFeature.CanClassic | CanFeature.CanFd | CanFeature.ListenOnly |
                                        CanFeature.Echo | CanFeature.ErrorFrame | CanFeature.TxTimeOut |
                                        CanFeature.Filters;

    public ICanFactory Factory => CanRegistry.Registry.Factory("Ixxat");

    public (IDeviceOptions, IDeviceInitOptionsConfigurator) GetDeviceOptions()
    {
        var options = new NullDeviceOptions(this);
        var cfg = new NullDeviceInitOptionsConfigurator();
        cfg.Init(options);
        return (options, cfg);
    }

    public (IBusOptions, IBusInitOptionsConfigurator) GetChannelOptions()
    {
        var options = new IxxatBusOptions(this);
        var cfg = new IxxatBusInitConfigurator();
        cfg.Init(options);
        return (options, cfg);
    }
}
