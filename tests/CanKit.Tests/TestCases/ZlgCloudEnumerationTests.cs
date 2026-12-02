using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using CanKit.Abstractions.SPI.Registry.Core.Endpoints;
using CanKit.Adapter.ZLG;
using FluentAssertions;
using Xunit;
using static CanKit.Adapter.ZLG.Native.ZLGCAN;

namespace CanKit.Tests.TestCases;

public class ZlgCloudEnumerationTests
{
    [Fact]
    public void Enumerate_Decodes_Utf8_Metadata_For_Each_Channel()
    {
        var endpoints = EnumerateDevice(channelCount: 2, device =>
        {
            Marshal.WriteInt32(device, Offset<ZCLOUD_DEVINFO>(nameof(ZCLOUD_DEVINFO.devIndex)), 7);
            var channelType = Offset<ZCLOUD_DEVINFO>(nameof(ZCLOUD_DEVINFO.channels))
                + Offset<ZCLOUD_CHNINFO>(nameof(ZCLOUD_CHNINFO.type));
            Marshal.WriteByte(device, channelType, 1);
            Marshal.WriteByte(device, channelType + Marshal.SizeOf<ZCLOUD_CHNINFO>(), 2);
            WriteText(device, nameof(ZCLOUD_DEVINFO.name), "中\0ignored");
            WriteText(device, nameof(ZCLOUD_DEVINFO.type), "云设备");
            WriteText(device, nameof(ZCLOUD_DEVINFO.id), "设备01");
            WriteText(device, nameof(ZCLOUD_DEVINFO.serial), "序列A");
            WriteText(device, nameof(ZCLOUD_DEVINFO.fwVer), "固件1");
            WriteText(device, nameof(ZCLOUD_DEVINFO.hwVer), "硬件2");
        });

        endpoints.Select(e => e.Endpoint).Should().Equal("zlg://ZCAN_CLOUD?index=7#ch0", "zlg://ZCAN_CLOUD?index=7#ch1");
        endpoints.Select(e => e.Title).Should().Equal("中-Channel0 (ZLGCloud)", "中-Channel1 (ZLGCloud)");
        endpoints.Select(e => e.Meta!["chnType"]).Should().Equal("1", "2");
        foreach (var endpoint in endpoints)
        {
            var meta = endpoint.Meta!;
            meta["name"].Should().Be("中");
            meta["devType"].Should().Be("云设备");
            meta["devId"].Should().Be("设备01");
            meta["serial"].Should().Be("序列A");
            meta["fwVer"].Should().Be("固件1");
            meta["hwVer"].Should().Be("硬件2");
        }
    }

    [Fact]
    public void Enumerate_Decodes_An_Unterminated_64_Byte_Name()
    {
        var name = new string('N', 61) + "中";
        var endpoints = EnumerateDevice(channelCount: 1, device =>
            WriteText(device, nameof(ZCLOUD_DEVINFO.name), name));

        endpoints.Single().Meta!["name"].Should().Be(name);
    }

    private static IReadOnlyList<BusEndpointInfo> EnumerateDevice(byte channelCount, Action<IntPtr> fillDevice)
    {
        var buffer = new byte[Marshal.SizeOf<ZCLOUD_USER_DATA>()];
        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var user = pin.AddrOfPinnedObject();
            Marshal.WriteIntPtr(user, Offset<ZCLOUD_USER_DATA>(nameof(ZCLOUD_USER_DATA.devCnt)), (IntPtr)1);
            var device = IntPtr.Add(user, Offset<ZCLOUD_USER_DATA>(nameof(ZCLOUD_USER_DATA.devices)));
            Marshal.WriteByte(device, Offset<ZCLOUD_DEVINFO>(nameof(ZCLOUD_DEVINFO.channelCnt)), channelCount);
            fillDevice(device);
            return ZlgEndpoint.ReadCloudEndpoints(user);
        }
        finally
        {
            pin.Free();
        }
    }

    private static void WriteText(IntPtr device, string field, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Marshal.Copy(bytes, 0, IntPtr.Add(device, Offset<ZCLOUD_DEVINFO>(field)), bytes.Length);
    }

    private static int Offset<T>(string field) => Marshal.OffsetOf<T>(field).ToInt32();
}
