using System;
using System.Globalization;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.SPI.Registry.Core.Endpoints;
using CanKit.Adapter.CANsub.Definitions;
using CanKit.Core;
using CanKit.Core.Endpoints;
using CanKit.Core.Exceptions;
using CanKit.Core.Registry;

namespace CanKit.Adapter.CANsub;

/// <summary>
/// Endpoint handler for scheme "cansub".
/// Format: cansub://&lt;address&gt;[:&lt;https port&gt;]/&lt;channel&gt; (or ?port=&lt;https port&gt;)
/// - address: device hostname (&lt;id&gt;-usb.local, &lt;id&gt;-eth.local) or IP address
/// - channel: 1 (CAN1) to 4, default 1
/// </summary>
internal static class CanSubEndpoint
{
    public static PreparedBusContext Prepare(CanEndpoint ep, Action<IBusInitOptionsConfigurator>? configure)
    {
        var parts = ep.Path.Split(['/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            throw new ArgumentException($"Missing CANsub address in endpoint '{ep.Original}'.");
        var channel = 1;
        if (parts.Length > 1 && (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out channel) || channel is < 1 or > 4))
            throw new ArgumentException($"Invalid CANsub channel '{parts[1]}' in endpoint '{ep.Original}'.");
        // The shared endpoint parser keeps only the host, so read a port in the address (host:8443) here.
        var port = new Uri(ep.Original).Port is > 0 and var authorityPort ? authorityPort : 443;
        if (ep.Query.TryGetValue("port", out var portText) &&
            (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
            throw new ArgumentException($"Invalid port '{portText}' in endpoint '{ep.Original}'.");

        var provider = CanRegistry.Registry.Resolve(CanSubDeviceType.CANsub);
        var (devOpt, devCfg) = provider.GetDeviceOptions();
        var (chOpt, chCfg) = provider.GetChannelOptions();
        ((CanSubBusInitConfigurator)chCfg)
            .UseAddress(parts[0], port)
            .UseChannelIndex(channel)
            .UseChannelName($"CAN{channel}");
        configure?.Invoke(chCfg);
        return new PreparedBusContext(provider, devOpt, devCfg, chOpt, chCfg);
    }

    public static ICanBus Open(CanEndpoint ep, Action<IBusInitOptionsConfigurator>? configure)
    {
        var (provider, devOpt, _, chOpt, chCfg) = Prepare(ep, configure);
        var device = provider.Factory.CreateDevice(devOpt)
            ?? throw new CanFactoryException(CanKitErrorCode.DeviceCreationFailed,
                $"Factory '{provider.Factory.GetType().FullName}' returned null device.");
        return CanBus.Open<CanSubBus, CanSubBusOptions, CanSubBusInitConfigurator>(
            device, (CanSubBusOptions)chOpt, (CanSubBusInitConfigurator)chCfg);
    }
}
