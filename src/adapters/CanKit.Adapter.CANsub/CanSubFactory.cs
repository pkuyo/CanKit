using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI.Factories;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Adapter.CANsub.Definitions;
using CanKit.Core.Definitions;

namespace CanKit.Adapter.CANsub;

public sealed class CanSubFactory : ICanFactory
{
    public ICanDevice CreateDevice(IDeviceOptions options) => new NullDevice<NullDeviceOptions>(options);

    public ICanBus CreateBus(ICanDevice device, IBusOptions options, ITransceiver transceiver,
        ICanModelProvider provider) => new CanSubBus(options, transceiver);

    public ITransceiver CreateTransceivers(IDeviceRTOptionsConfigurator deviceOptions,
        IBusInitOptionsConfigurator busOptions) => new CanSubTransceiver();

    public bool Support(DeviceType deviceType) => deviceType == CanSubDeviceType.CANsub;
}
