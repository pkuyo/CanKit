using System.Runtime.InteropServices;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.SPI.Common;

namespace CanKit.Adapter.Ixxat.Native;

// CANMSG2 has the same message identifier, flags and data prefix as CANMSG.
// The Classic API uses a separate 20-byte structure with a 32-bit timestamp.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct VciMessage
{
    public const byte DataFrame = 0, Error = 2, TimeOverrun = 5, TimeReset = 6;
    public readonly bool Overflow => (Flags & 0x10) != 0;
    public byte FirstByte => Data[0];

    public uint Time;
    public uint Reserved;
    public uint Id;
    public byte Type, Extra, Flags, Accept;
    public fixed byte Data[64];

    private const byte Extended = 0x80, Remote = 0x40, SelfReception = 0x20;
    private const byte Edl = 4, Brs = 8, Esi = 16;
    public readonly bool IsEcho => (Flags & SelfReception) != 0;

    public static VciMessage Encode(in CanFrame frame, bool echo)
    {
        VciMessage msg = default;
        msg.Id = (uint)frame.ID;
        msg.Flags = frame.Dlc;
        if (frame.IsExtendedFrame) msg.Flags |= Extended;
        if (frame.IsRemoteFrame) msg.Flags |= Remote;
        if (frame.FrameKind == CanFrameType.CanFd)
        {
            msg.Extra = Edl;
            if (frame.BitRateSwitch) msg.Extra |= Brs;
            if (frame.ErrorStateIndicator) msg.Extra |= Esi;
        }
        if (echo) msg.Flags |= SelfReception;
        frame.Data.Span.CopyTo(new Span<byte>(msg.Data, 64));
        return msg;
    }

    public CanFrame Decode(IBufferAllocator allocator)
    {
        bool fd = (Extra & Edl) != 0;
        bool remote = !fd && (Flags & Remote) != 0;
        var data = allocator.Rent(remote ? 0 : fd ? CanFrame.DlcToLen((byte)(Flags & 15)) : Math.Min(8, Flags & 15));
        try
        {
            fixed (byte* bytes = Data)
                new ReadOnlySpan<byte>(bytes, data.Memory.Length).CopyTo(data.Memory.Span);
            if (fd) return CanFrame.Fd((int)Id, data, (Extra & Brs) != 0, (Extra & Esi) != 0, (Flags & Extended) != 0,
                allocator.FrameNeedDispose);
            return CanFrame.Classic((int)Id, data, (Flags & Extended) != 0, remote, allocator.FrameNeedDispose);
        }
        catch
        {
            data.Dispose();
            throw;
        }
    }
}
