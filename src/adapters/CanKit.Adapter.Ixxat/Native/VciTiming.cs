using System.Runtime.InteropServices;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core.Exceptions;

namespace CanKit.Adapter.Ixxat.Native;

// VCI CANBTP. In non-raw mode segment lengths are relative weights, including
// the sync segment in TS1. The driver derives the actual controller registers.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct VciBitTiming
{
    public uint Mode, BitsPerSecond;
    public ushort Ts1, Ts2, Sjw, Tdo;

    public static VciBitTiming From(CanPhaseTiming phase, bool data)
    {
        if (phase.Bitrate is not { } rate || phase.IsSegment || phase.SamplePointPermille.HasValue)
            throw new CanBusConfigurationException("Ixxat CAN FD requires a preset bitrate for each phase.");
        (int ts1, int ts2, int tdo) = (data, rate) switch
        {
            (false, 250_000 or 500_000 or 1_000_000) => (6400, 1600, 0),
            (true, 500_000) => (6400, 1600, 6400),
            (true, 1_000_000 or 2_000_000) => (1600, 400, 1600),
            (true, 4_000_000) => (800, 200, 800),
            (true, 5_000_000) => (600, 200, 600),
            (true, 8_000_000) => (400, 100, 250),
            _ => throw new CanBusConfigurationException($"Unsupported Ixxat CAN FD bitrate {rate}.")
        };
        return new VciBitTiming
        {
            BitsPerSecond = rate,
            Ts1 = (ushort)ts1,
            Ts2 = (ushort)ts2,
            Sjw = (ushort)ts2,
            Tdo = (ushort)tdo
        };
    }
}

internal sealed class VciTiming
{
    public readonly byte Btr0, Btr1;
    public readonly VciBitTiming Nominal, Data;
    public bool IsFd => Nominal.BitsPerSecond != 0;

    public VciTiming(CanBusTiming timing)
    {
        if (timing.Fd is { } fd && fd.clockMHz == null)
        {
            Nominal = VciBitTiming.From(fd.Nominal, false);
            Data = VciBitTiming.From(fd.Data, true);
            return;
        }

        if (timing.Classic is not { clockMHz: null, Nominal: { IsSegment: false, SamplePointPermille: null } } classic)
            throw new CanBusConfigurationException("Ixxat requires preset timing without a custom clock or sample point.");

        // VCI CAN_BT0_* and CAN_BT1_* register presets.
        (int btr0, int btr1) = classic.Nominal.Bitrate switch
        {
            10_000 => (0x31, 0x1C),
            20_000 => (0x18, 0x1C),
            50_000 => (0x09, 0x1C),
            100_000 => (0x04, 0x1C),
            125_000 => (0x03, 0x1C),
            250_000 => (0x01, 0x1C),
            500_000 => (0x00, 0x1C),
            666_667 or 667_000 => (0x00, 0x18),
            800_000 => (0x00, 0x16),
            1_000_000 => (0x00, 0x14),
            _ => throw new CanBusConfigurationException($"Unsupported Ixxat Classic bitrate {classic.Nominal.Bitrate}.")
        };
        Btr0 = (byte)btr0;
        Btr1 = (byte)btr1;
    }
}
