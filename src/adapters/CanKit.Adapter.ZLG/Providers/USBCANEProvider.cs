using System.Collections.Generic;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Adapter.ZLG.Definitions;
using CanKit.Core.Definitions;

namespace CanKit.Adapter.ZLG.Providers;

public class USBCANEProvider(DeviceType deviceType) : ZlgCanProvider
{
    public override DeviceType DeviceType => deviceType;

    public override CanFeature StaticFeatures => base.StaticFeatures |
                                                 CanFeature.RangeFilter |
                                                 (SupportsHardwareCyclicTx ? CanFeature.CyclicTx : (CanFeature)0);

    private bool SupportsHardwareCyclicTx =>
        (ZlgDeviceKind)((ZlgDeviceType)deviceType).Code is ZlgDeviceKind.ZCAN_USBCAN_2E_U or
            ZlgDeviceKind.ZCAN_USBCAN_4E_U or
            ZlgDeviceKind.ZCAN_USBCAN_8E_U;

}

public sealed class USBCANEProviderGroup : ICanModelProviderGroup
{
    public IEnumerable<DeviceType> SupportedDeviceTypes =>
    [
        ZlgDeviceType.ZCAN_PCI5010U,
        ZlgDeviceType.ZCAN_PCI5020U,
        ZlgDeviceType.ZCAN_USBCAN_E_U,
        ZlgDeviceType.ZCAN_USBCAN_2E_U,
        ZlgDeviceType.ZCAN_USBCAN_4E_U,
        ZlgDeviceType.ZCAN_USBCAN_8E_U
    ];

    public ICanModelProvider Create(DeviceType deviceType)
    {
        return new USBCANEProvider(deviceType);
    }
}
