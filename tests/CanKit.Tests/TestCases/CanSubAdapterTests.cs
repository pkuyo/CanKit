using System;
using System.Collections.Generic;
using System.Linq;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Adapter.CANsub;
using CanKit.Adapter.CANsub.Definitions;
using CanKit.Adapter.CANsub.Protocol;
using CanKit.Core;
using CanKit.Core.Definitions;
using CanKit.Core.Exceptions;
using CanKit.Abstractions.SPI.Registry.Core.Endpoints;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

/// <summary>
/// CANsub wire format (test vectors from the CANsub WebSocket API documentation) and channel configuration;
/// no device is contacted.
/// </summary>
public class CanSubAdapterTests
{
    private static byte[] Hex(string s) =>
        s.Split(' ').Select(b => Convert.ToByte(b, 16)).ToArray();

    private static List<CanSubRecord> Decode(params string[] chunks)
    {
        var decoder = new CanSubProtocol.Decoder();
        var records = new List<CanSubRecord>();
        foreach (var chunk in chunks)
            decoder.Decode(new ArraySegment<byte>(Hex(chunk)), records);
        return records;
    }

    [Fact]
    public void Unterminated_Frame_Is_Dropped_Once_It_Exceeds_The_Buffer_Limit()
    {
        var decoder = new CanSubProtocol.Decoder();
        var records = new List<CanSubRecord>();

        // A start flag followed by noise that never closes the frame.
        var noise = new byte[1024];
        noise[0] = 0x7E;
        for (var i = 1; i < noise.Length; i++) noise[i] = 0x55;
        decoder.Decode(new ArraySegment<byte>(noise), records);
        for (var sent = noise.Length; sent <= CanSubProtocol.Decoder.MaxPendingBytes; sent += 1024)
            decoder.Decode(new ArraySegment<byte>(noise, 1, noise.Length - 1), records);

        decoder.PendingBytes.Should().BeLessThanOrEqualTo(CanSubProtocol.Decoder.MaxPendingBytes);

        // A valid frame (TV-02) is decoded afterwards: the stream has resynchronised.
        decoder.Decode(new ArraySegment<byte>(Hex("7E 39 5D 18 27 C0 00 01 9F FF FF FF 00 82 83 9F 92 7E")), records);
        records.Should().ContainSingle().Which.Id.Should().Be(0x1FFFFFFF);
    }

    [Fact]
    public void Decodes_Extended_Id_Frame() // TV-02
    {
        var r = Decode("7E 39 5D 18 27 C0 00 01 9F FF FF FF 00 82 83 9F 92 7E").Single();
        r.Id.Should().Be(0x1FFFFFFF);
        r.Extended.Should().BeTrue();
        r.Data.Should().Equal(0x00);
    }

    [Fact]
    public void Decodes_Fd_Frame_With_Brs_And_Tx_Acknowledgement() // TV-05, TV-08
    {
        var records = Decode("7E 00 00 00 00 00 00 C1 00 01 00 34 60 D0 54 7E",
            "7E 00 00 00 00 00 00 11 00 01 00 12 34 69 CD 7E");
        records[0].Fd.Should().BeTrue();
        records[0].RtrOrBrs.Should().BeTrue();
        records[1].Tx.Should().BeTrue();
    }

    [Fact]
    public void Reassembles_Split_Frames_And_Skips_Bad_Crc() // TV-10, TV-15, TV-20
    {
        var records = Decode("7E", "00 00 00 00 00 00", "01", "00 01", "00", "42 2D 3E 52", "7E",
            "7E 00 00 00 00 00 00 01 00 02 02 00 00 00 00 7E",
            "7E 00 00 00 00 00 00 20 00 00 00 00 00 00 01 00 01 00 EE D4 28 4E 7E");
        records.Select(r => r.ErrorType).Should().Equal(null, 0, null);
        records.Where(r => r.ErrorType is null).Select(r => r.Id).Should().Equal(1, 1);
    }

    private const string FrameA = "39 5D 18 27 C0 00 01 9F FF FF FF 00 82 83 9F 92"; // TV-02, extended
    private const string FrameB = "00 00 00 00 00 00 C1 00 01 00 34 60 D0 54"; // TV-05, FD
    private const string FrameC = "00 00 00 00 00 00 11 00 01 00 12 34 69 CD"; // TV-08, TX acknowledgement

    [Fact]
    public void Decodes_Frames_That_Share_A_Flag()
    {
        var records = Decode($"7E {FrameA} 7E {FrameB} 7E {FrameC} 7E");
        records.Select(r => r.Extended).Should().Equal(true, false, false);
        records[1].Fd.Should().BeTrue();
        records[2].Tx.Should().BeTrue();
    }

    [Fact]
    public void Skips_Doubled_Flags()
    {
        var records = Decode($"7E 7E {FrameA} 7E 7E 7E {FrameB} 7E 7E");
        records.Select(r => r.Extended).Should().Equal(true, false);
    }

    [Fact]
    public void Decodes_A_Valid_Frame_After_A_Crc_Failure()
    {
        var corrupted = FrameA.Substring(0, FrameA.Length - 2) + "93";
        Decode($"7E {corrupted} 7E {FrameB} 7E").Single().Fd.Should().BeTrue();
        Decode($"7E {corrupted} 7E 7E {FrameB} 7E").Single().Fd.Should().BeTrue();
    }

    [Fact]
    public void Reassembles_Frames_Split_Across_Messages_With_A_Shared_Flag()
    {
        var records = Decode("7E 39 5D 18", "27 C0 00 01 9F FF FF FF 00 82 83 9F 92 7E 00 00", "00 00 00 00 C1 00 01 00 34",
            "60 D0 54", "7E");
        records.Select(r => r.Extended).Should().Equal(true, false);
        records[1].Fd.Should().BeTrue();
    }

    [Fact]
    public void Encodes_With_Byte_Stuffing() // TV-16
    {
        var payload = new List<byte>();
        CanSubProtocol.AppendFrame(payload, CanFrame.Classic(1, Hex("7E 7E 7E 7E 7D 7D 7D 7D")));
        CanSubProtocol.Encode(payload).Should().Equal(Hex(
            "7E 00 00 00 00 00 00 08 00 01 7D 5E 7D 5E 7D 5E 7D 5E 7D 5D 7D 5D 7D 5D 7D 5D 67 49 97 08 7E"));
    }

    [Fact]
    public void Fd_Timing_Uses_The_80_MHz_Clock()
    {
        var json = CanSubBus.PhyJson(CanProtocolMode.CanFd, CanBusTiming.FdDefault(500_000, 2_000_000),
            ChannelWorkMode.Echo, errorFrames: false);
        json.Should().Contain("\"timing\":{\"brp\":2,\"seg1\":63,\"seg2\":16,\"sjw\":4}")
            .And.Contain("\"timing_data\":{\"brp\":2,\"seg1\":15,\"seg2\":4,\"sjw\":4}")
            .And.Contain("\"tx_ack_frames\":true");
    }

    [Fact]
    public void Filters_Map_To_Device_Filters()
    {
        CanSubBus.FiltersJson([]).Should().HaveCount(2, "the device accepts nothing without a filter");
        var filters = CanSubBus.FiltersJson([
            new FilterRule.Mask(0x123, 0x7FF),
            new FilterRule.Range(0x18FEF100, 0x18FEF1FF, CanFilterIDType.Extend)
        ]);
        filters.Should().Equal(
            "{\"is_extended\":false,\"is_range\":false,\"f1\":291,\"f2\":2047}",
            "{\"is_extended\":true,\"is_range\":true,\"f1\":419361024,\"f2\":419361279}");
    }

    [Fact]
    public void Filters_Are_Limited_To_The_Id_Width()
    {
        CanSubBus.FiltersJson([
            new FilterRule.Mask(0x123, uint.MaxValue),
            new FilterRule.Mask(0xFFFF_FFFF, uint.MaxValue, CanFilterIDType.Extend),
            new FilterRule.Range(0x100, uint.MaxValue),
            new FilterRule.Range(0x7FF, 0xFFFF)
        ]).Should().Equal(
            "{\"is_extended\":false,\"is_range\":false,\"f1\":291,\"f2\":2047}",
            "{\"is_extended\":true,\"is_range\":false,\"f1\":536870911,\"f2\":536870911}",
            "{\"is_extended\":false,\"is_range\":true,\"f1\":256,\"f2\":2047}",
            "{\"is_extended\":false,\"is_range\":true,\"f1\":2047,\"f2\":2047}");
    }

    [Fact]
    public void Range_Above_The_Id_Width_Is_Rejected()
    {
        var standard = () => CanSubBus.FiltersJson([new FilterRule.Range(0x900, 0xFFFF)]);
        standard.Should().Throw<CanBusConfigurationException>();
        var extended = () => CanSubBus.FiltersJson([new FilterRule.Range(0x2000_0000, 0x2000_00FF, CanFilterIDType.Extend)]);
        extended.Should().Throw<CanBusConfigurationException>();
    }

    [Fact]
    public void Id_List_Must_Be_A_Plain_Array()
    {
        CanSubConnection.JsonIntArray("[0,64]").Should().Equal(0, 64);
        CanSubConnection.JsonIntArray("[]").Should().BeEmpty();
        var objects = () => CanSubConnection.JsonIntArray("[{\"id\":1,\"f1\":291}]").ToList();
        objects.Should().Throw<FormatException>();
    }

    [Theory]
    [InlineData("cansub://192.168.1.10/0")]
    [InlineData("cansub://192.168.1.10/5")]
    [InlineData("cansub://192.168.1.10/1?port=0")]
    [InlineData("cansub://192.168.1.10/1?port=65536")]
    public void Endpoint_Rejects_Channel_And_Port_Out_Of_Range(string endpoint)
    {
        var open = () => CanBus.Open(endpoint);
        open.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("cansub://192.168.1.10/1", 443)]
    [InlineData("cansub://192.168.1.10:8443/1", 8443)]
    [InlineData("cansub://192.168.1.10/1?port=8443", 8443)]
    public void Endpoint_Reads_The_Port(string endpoint, int port)
    {
        var context = CanSubEndpoint.Prepare(CanEndpoint.Parse(endpoint), null);
        ((CanSubBusOptions)context.BusOptions).Port.Should().Be(port);
    }

    [Theory]
    [InlineData("", 1, 443)]
    [InlineData("192.168.1.10", 0, 443)]
    [InlineData("192.168.1.10", 1, 0)]
    public void Typed_Options_Are_Checked_Before_Connecting(string address, int channel, int port)
    {
        var open = () => CanBus.Open<CanSubBus, CanSubBusOptions, CanSubBusInitConfigurator>(
            CanSubDeviceType.CANsub, cfg => cfg.UseAddress(address, port).UseChannelIndex(channel));
        open.Should().Throw<CanBusConfigurationException>();
    }

    [Fact]
    public void Invalid_Filter_Is_Reported_As_Configuration_Error_Before_Connecting()
    {
        // The address is unreachable on purpose: the filter must be rejected before any connection is attempted.
        var open = () => CanBus.Open<CanSubBus, CanSubBusOptions, CanSubBusInitConfigurator>(
            CanSubDeviceType.CANsub,
            cfg => cfg.UseAddress("cankit-test.invalid", 443).UseChannelIndex(1)
                .RangeFilter(0x900, 0xFFF, CanFilterIDType.Standard));
        open.Should().Throw<CanBusConfigurationException>().Which.Message.Should().Contain("above the 11-bit");
    }

    [Fact]
    public void Batch_With_An_Fd_Frame_Is_Rejected_As_A_Whole_On_A_Classic_Bus()
    {
        CanFrame[] batch = [CanFrame.Classic(1, Hex("01")), CanFrame.Fd(2, Hex("02")), CanFrame.Classic(3, Hex("03"))];

        var classic = () => CanSubBus.EncodeFrames(batch, CanProtocolMode.Can20);
        classic.Should().Throw<InvalidOperationException>();
        CanSubBus.EncodeFrames(batch, CanProtocolMode.CanFd).Should().HaveCount(3);
    }

    [Fact]
    public void Endpoint_Is_Registered()
    {
        CanBus.QueryCapabilities("cansub://192.168.1.10/2").Features
            .Should().HaveFlag(CanFeature.CanFd);
    }

#if !NET7_0_OR_GREATER
    [Fact]
    public void Certificate_Validation_Stays_Registered_Until_The_Last_Connection_Is_Gone()
    {
        const string host = "cankit-test.invalid";
        using var a = new CanSubConnection(host, 443, 1);
        using var b = new CanSubConnection(host, 443, 2);

        // B registers after A, then closes first: A is still validated.
        CanSubConnection.LegacyValidation.Register(host, a);
        CanSubConnection.LegacyValidation.Register(host, b);
        CanSubConnection.LegacyValidation.Unregister(host, b);
        CanSubConnection.LegacyValidation.Find(host).Should().BeSameAs(a);
        CanSubConnection.LegacyValidation.Unregister(host, a);
        CanSubConnection.LegacyValidation.Find(host).Should().BeNull();

        // A closes first: B is still validated.
        CanSubConnection.LegacyValidation.Register(host, a);
        CanSubConnection.LegacyValidation.Register(host, b);
        CanSubConnection.LegacyValidation.Unregister(host, a);
        CanSubConnection.LegacyValidation.Find(host).Should().BeSameAs(b);
        CanSubConnection.LegacyValidation.Unregister(host, b);
        CanSubConnection.LegacyValidation.Find(host).Should().BeNull();
    }
#endif
}
