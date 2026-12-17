using System.Globalization;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.SPI.Registry.Core.Endpoints;
using CanKit.Adapter.Ixxat.Definitions;
using CanKit.Adapter.Ixxat.Native;
using CanKit.Core;
using CanKit.Core.Endpoints;
using CanKit.Core.Exceptions;
using CanKit.Core.Registry;

namespace CanKit.Adapter.Ixxat;

internal static class IxxatEndpoint
{
    public static IEnumerable<BusEndpointInfo> Enumerate()
    {
        foreach (var (device, channel, name) in VciChannel.Discover())
        {
            yield return new BusEndpointInfo
            {
                Scheme = "ixxat",
                Endpoint = $"ixxat://{device}/{channel}",
                Title = $"{name} CAN {channel} (Ixxat device {device})",
                DeviceType = IxxatDeviceType.Vci4
            };
        }
    }

    public static PreparedBusContext Prepare(CanEndpoint ep, Action<IBusInitOptionsConfigurator>? configure)
    {
        // Uri.Host normalizes a numeric authority such as "1" to "0.0.0.1".
        const string prefix = "ixxat://";
        var parts = ep.Original.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? ep.Original.Substring(prefix.Length).Split('/')
            : Array.Empty<string>();
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var device) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var channel))
            throw new CanBusConfigurationException($"Expected ixxat://<device>/<channel>, got '{ep.Original}'.");

        var provider = CanRegistry.Registry.Resolve(IxxatDeviceType.Vci4);
        var (devOpt, devCfg) = provider.GetDeviceOptions();
        var (chOpt, chCfg) = provider.GetChannelOptions();
        ((IxxatBusInitConfigurator)chCfg).UseDeviceIndex(device).UseChannelIndex(channel);
        configure?.Invoke(chCfg);
        return new PreparedBusContext(provider, devOpt, devCfg, chOpt, chCfg);
    }

    public static ICanBus Open(CanEndpoint ep, Action<IBusInitOptionsConfigurator>? configure)
    {
        var (provider, devOpt, _, chOpt, cfg) = Prepare(ep, configure);
        var device = provider.Factory.CreateDevice(devOpt)
            ?? throw new CanFactoryException(CanKitErrorCode.DeviceCreationFailed, "Could not create Ixxat device.");
        return CanBus.Open<ICanBus, IxxatBusOptions, IxxatBusInitConfigurator>(
            device, (IxxatBusOptions)chOpt, (IxxatBusInitConfigurator)cfg);
    }
}
