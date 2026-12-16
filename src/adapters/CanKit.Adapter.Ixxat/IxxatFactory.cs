using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI.Factories;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Adapter.Ixxat.Definitions;
using CanKit.Core.Definitions;

namespace CanKit.Adapter.Ixxat;

public sealed class IxxatFactory : ICanFactory
{
    public ICanDevice CreateDevice(IDeviceOptions options) => new NullDevice<NullDeviceOptions>(options);

    public ICanBus CreateBus(ICanDevice device, IBusOptions options, ITransceiver transceiver,
        ICanModelProvider provider) => new IxxatBus((IxxatBusOptions)options, transceiver);

    public ITransceiver CreateTransceivers(IDeviceRTOptionsConfigurator deviceOptions,
        IBusInitOptionsConfigurator busOptions) => new IxxatTransceiver();

    public bool Support(DeviceType deviceType) => deviceType == IxxatDeviceType.Vci4;
}
