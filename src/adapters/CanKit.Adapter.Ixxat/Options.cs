using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI;
using CanKit.Abstractions.SPI.Common;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Core.Definitions;
using CanKit.Core.Diagnostics;

namespace CanKit.Adapter.Ixxat;

public sealed class IxxatBusOptions(ICanModelProvider provider) : IBusOptions
{
    public int ChannelIndex { get; set; }
    public string? ChannelName { get; set; }
    public CanBusTiming BitTiming { get; set; } = CanBusTiming.ClassicDefault();
    public bool InternalResistance { get; set; }
    public ChannelWorkMode WorkMode { get; set; } = ChannelWorkMode.Normal;
    public TxRetryPolicy TxRetryPolicy { get; set; } = TxRetryPolicy.AlwaysRetry;
    public CanProtocolMode ProtocolMode
    {
        get => BitTiming.Fd.HasValue ? CanProtocolMode.CanFd : CanProtocolMode.Can20;
        set
        {
            if (value == ProtocolMode) return;
            BitTiming = value switch
            {
                CanProtocolMode.Can20 => CanBusTiming.ClassicDefault(),
                CanProtocolMode.CanFd => CanBusTiming.FdDefault(),
                _ => throw new ArgumentOutOfRangeException(nameof(value))
            };
        }
    }
    public ICanFilter Filter { get; set; } = new CanFilter();
    public CanFeature EnabledSoftwareFallback { get; set; } = CanFeature.CyclicTx;
    public Capability Capabilities { get; set; } = new(provider.StaticFeatures);
    public bool AllowErrorInfo { get; set; }
    public int AsyncBufferCapacity { get; set; } = 0;
    public IBufferAllocator BufferAllocator { get; set; } = new DefaultBufferAllocator();
    public CanExceptionPolicy? ExceptionPolicy { get; set; }
    public CanFeature Features { get; set; } = provider.StaticFeatures;

    public int DeviceIndex { get; set; }
}

public sealed class IxxatBusInitConfigurator : BusInitOptionsConfigurator<IxxatBusOptions, IxxatBusInitConfigurator>
{
    public IxxatBusInitConfigurator UseDeviceIndex(int index)
    {
        Options.DeviceIndex = index;
        return this;
    }
}

public sealed class IxxatBusRtConfigurator : BusRtOptionsConfigurator<IxxatBusOptions, IxxatBusRtConfigurator>
{
    public int DeviceIndex => Options.DeviceIndex;
}
