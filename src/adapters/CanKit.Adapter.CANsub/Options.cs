using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI;
using CanKit.Abstractions.SPI.Common;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Core.Definitions;
using CanKit.Core.Diagnostics;

namespace CanKit.Adapter.CANsub;

public sealed class CanSubBusOptions(ICanModelProvider provider) : IBusOptions
{
    public int ChannelIndex { get; set; } = 1;
    public string? ChannelName { get; set; }
    public CanBusTiming BitTiming { get; set; } = CanBusTiming.ClassicDefault();
    public bool InternalResistance { get; set; }
    public ChannelWorkMode WorkMode { get; set; } = ChannelWorkMode.Normal;
    public TxRetryPolicy TxRetryPolicy { get; set; } = TxRetryPolicy.AlwaysRetry;
    public CanProtocolMode ProtocolMode { get; set; } = CanProtocolMode.Can20;
    public ICanFilter Filter { get; set; } = new CanFilter();
    public CanFeature EnabledSoftwareFallback { get; set; } = CanFeature.CyclicTx;
    public Capability Capabilities { get; set; } = new(provider.StaticFeatures);
    public bool AllowErrorInfo { get; set; }
    public int AsyncBufferCapacity { get; set; } = 0;
    public IBufferAllocator BufferAllocator { get; set; } = new DefaultBufferAllocator();
    public CanExceptionPolicy? ExceptionPolicy { get; set; }
    public CanFeature Features { get; set; } = provider.StaticFeatures;

    /// <summary>Device hostname (<c>&lt;id&gt;-usb.local</c>, <c>&lt;id&gt;-eth.local</c>) or IP address.</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>HTTPS port of the device API.</summary>
    public int Port { get; set; } = 443;
}

public sealed class CanSubBusInitConfigurator
    : BusInitOptionsConfigurator<CanSubBusOptions, CanSubBusInitConfigurator>
{
    public CanSubBusInitConfigurator UseAddress(string address, int port = 443)
    {
        Options.Address = address;
        Options.Port = port;
        return this;
    }
}

public sealed class CanSubBusRtConfigurator
    : BusRtOptionsConfigurator<CanSubBusOptions, CanSubBusRtConfigurator>
{
    public string Address => Options.Address;
}
