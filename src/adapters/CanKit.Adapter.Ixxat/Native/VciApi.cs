#if !FAKE
using System.Runtime.InteropServices;
using System.Text;

namespace CanKit.Adapter.Ixxat.Native;

// Native VCI definitions, packed as in vciType.h, vciCtrlType.h and CANtype.h.
// Handles belong to the library which created them. Never pass them between DLLs.
[StructLayout(LayoutKind.Explicit, Size = 304)]
internal unsafe struct VciDeviceInfo
{
    [FieldOffset(0)] public long ObjectId;
    [FieldOffset(48)] private fixed byte _description[128];

    public string Name
    {
        get
        {
            fixed (byte* text = _description)
            {
                int length = 0;
                while (length < 128 && text[length] != 0) length++;
                return Encoding.ASCII.GetString(text, length);
            }
        }
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct VciDeviceCaps
{
    public ushort Count;
    private fixed ushort _types[32];

    public int CanCount()
    {
        int count = 0;
        for (int i = 0; i < Count && i < 32; ++i)
            if ((_types[i] >> 8) == 1) count++; // VCI_BUS_CAN
        return count;
    }
}

[StructLayout(LayoutKind.Explicit, Size = 32)]
internal struct ClassicCaps
{
    [FieldOffset(4)] public uint Features;
    [FieldOffset(8)] public uint Clock;
    [FieldOffset(12)] public uint Divisor;
}

[StructLayout(LayoutKind.Explicit, Size = 108)]
internal struct FdCaps
{
    [FieldOffset(4)] public uint Features;
    [FieldOffset(76)] public uint Clock;
    [FieldOffset(80)] public uint Divisor;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct ClassicMessage
{
    public uint Time, Id;
    public byte Type, Extra, Flags, Accept;
    public fixed byte Data[8];

    public static ClassicMessage From(VciMessage msg)
    {
        var classic = new ClassicMessage { Id = msg.Id, Flags = msg.Flags };
        Buffer.MemoryCopy(msg.Data, classic.Data, 8, 8);
        return classic;
    }

    public VciMessage ToMessage()
    {
        var msg = new VciMessage { Time = Time, Id = Id, Type = Type, Flags = Flags };
        fixed (byte* bytes = Data)
            Buffer.MemoryCopy(bytes, msg.Data, 64, 8);
        return msg;
    }
}

internal static class ClassicApi
{
    public const string Library = "vcinpl.dll";

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciInitialize();

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciEnumDeviceOpen(out nint iterator);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciEnumDeviceNext(nint iterator, out VciDeviceInfo info);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciEnumDeviceClose(nint iterator);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciDeviceOpen(ref long id, out nint device);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciDeviceClose(nint device);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelOpen(nint device, uint index, int exclusive, out nint channel);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelInitialize(nint channel, ushort rxSize, ushort rxThreshold,
        ushort txSize, ushort txThreshold);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelActivate(nint channel, int enable);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelReadMessage(nint channel, uint timeout, out ClassicMessage message);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelSendMessage(nint channel, uint timeout, ref ClassicMessage message);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelClose(nint channel);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlOpen(nint device, uint index, out nint control);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlGetCaps(nint control, out ClassicCaps caps);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlInitialize(nint control, byte mode, byte btr0, byte btr1);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlStart(nint control, int start);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlClose(nint control);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciDeviceGetCaps(nint device, out VciDeviceCaps caps);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlSetAccFilter(nint control, int extended, uint code, uint mask);
}

internal static class FdApi
{
    public const string Library = "vcinpl2.dll";

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciInitialize();

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciEnumDeviceOpen(out nint iterator);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciEnumDeviceNext(nint iterator, out VciDeviceInfo info);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciEnumDeviceClose(nint iterator);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciDeviceOpen(ref long id, out nint device);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint vciDeviceClose(nint device);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelOpen(nint device, uint index, int exclusive, out nint channel);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelInitialize(nint channel, ushort rxSize, ushort rxThreshold,
        ushort txSize, ushort txThreshold, uint filterSize, byte filterMode);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelActivate(nint channel, int enable);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelReadMessage(nint channel, uint timeout, out VciMessage message);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelSendMessage(nint channel, uint timeout, ref VciMessage message);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canChannelClose(nint channel);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlOpen(nint device, uint index, out nint control);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlGetCaps(nint control, out FdCaps caps);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlInitialize(nint control, byte mode, byte extendedMode,
        byte standardFilter, byte extendedFilter, uint standardIds, uint extendedIds,
        ref VciBitTiming nominal, ref VciBitTiming data);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlStart(nint control, int start);

    [DllImport(Library, ExactSpelling = true)]
    public static extern uint canControlClose(nint control);
}
#endif
