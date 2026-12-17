using System;
using System.Collections.Generic;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;

namespace CanKit.Adapter.CANsub.Protocol;

/// <summary>
/// One CAN frame record of the CANsub WebSocket API.
/// </summary>
internal readonly struct CanSubRecord(
    ulong timestampUs, int id, bool extended, bool fd, bool rtrOrBrs, bool esi, bool tx, byte[] data,
    int? errorType = null)
{
    public ulong TimestampUs { get; } = timestampUs;
    public int Id { get; } = id;
    public bool Extended { get; } = extended;
    public bool Fd { get; } = fd;
    /// <summary>RTR for classic frames, BRS for CAN FD frames.</summary>
    public bool RtrOrBrs { get; } = rtrOrBrs;
    public bool Esi { get; } = esi;
    /// <summary>Transmit acknowledgement of a frame sent by this client.</summary>
    public bool Tx { get; } = tx;
    public byte[] Data { get; } = data;
    /// <summary>Error frame type (0 bit, 1 ACK, 2 form, 3 stuff, 4 CRC), or null for a data frame.</summary>
    public int? ErrorType { get; } = errorType;
}

/// <summary>
/// CANsub WebSocket frame format: HDLC frames (0x7E boundaries, 0x7D byte stuffing, big-endian IEEE CRC32)
/// carrying one or more serialized CAN frames (6-byte timestamp, flags, 2- or 4-byte ID, payload).
/// </summary>
internal static class CanSubProtocol
{
    private const byte Boundary = 0x7E;
    private const byte Escape = 0x7D;
    private const byte FlagFdf = 0x80;
    private const byte FlagRtrBrs = 0x40;
    private const byte FlagEsi = 0x20;
    private const byte FlagTx = 0x10;
    private const int HeaderSize = 7;

    /// <summary>Payload size at which a batch is closed (an HDLC frame should fit one Ethernet frame).</summary>
    public const int MaxBatchSize = 1200;

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[i] = c;
        }
        return table;
    }

    internal static uint Crc32(IReadOnlyList<byte> data, int count)
    {
        var crc = 0xFFFFFFFFu;
        for (var i = 0; i < count; i++)
        {
            crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    /// <summary>
    /// Serializes a frame and appends it to <paramref name="payload"/>. The device sets the timestamp.
    /// </summary>
    public static void AppendFrame(List<byte> payload, in CanFrame frame)
    {
        var data = frame.Data.Span;
        byte flags = frame.Dlc;
        if (frame.FrameKind == CanFrameType.CanFd)
        {
            flags |= FlagFdf;
            if (frame.BitRateSwitch) flags |= FlagRtrBrs;
            if (frame.ErrorStateIndicator) flags |= FlagEsi;
        }
        else if (frame.IsRemoteFrame)
        {
            flags |= FlagRtrBrs;
        }

        for (var i = 0; i < 6; i++) payload.Add(0);
        payload.Add(flags);
        if (frame.IsExtendedFrame)
        {
            var id = (uint)frame.ID | 0x80000000u;
            payload.Add((byte)(id >> 24));
            payload.Add((byte)(id >> 16));
            payload.Add((byte)(id >> 8));
            payload.Add((byte)id);
        }
        else
        {
            payload.Add((byte)(frame.ID >> 8));
            payload.Add((byte)frame.ID);
        }

        if (!frame.IsRemoteFrame)
        {
            foreach (var b in data) payload.Add(b);
        }
    }

    /// <summary>
    /// Wraps serialized frames in an HDLC frame.
    /// </summary>
    public static byte[] Encode(List<byte> payload)
    {
        var crc = Crc32(payload, payload.Count);
        var output = new List<byte>(payload.Count + 16) { Boundary };
        foreach (var b in payload) Stuff(output, b);
        Stuff(output, (byte)(crc >> 24));
        Stuff(output, (byte)(crc >> 16));
        Stuff(output, (byte)(crc >> 8));
        Stuff(output, (byte)crc);
        output.Add(Boundary);
        return output.ToArray();
    }

    private static void Stuff(List<byte> output, byte b)
    {
        if (b is Boundary or Escape)
        {
            output.Add(Escape);
            output.Add((byte)(b ^ 0x20));
        }
        else
        {
            output.Add(b);
        }
    }

    /// <summary>
    /// Incremental decoder for the device-to-client stream; HDLC frames may span WebSocket messages.
    /// </summary>
    internal sealed class Decoder
    {
        /// <summary>Upper bound for bytes held while waiting for a closing flag.</summary>
        internal const int MaxPendingBytes = 64 * 1024;

        private readonly List<byte> _buffer = new();

        /// <summary>Bytes of an incomplete frame still waiting for their closing flag.</summary>
        internal int PendingBytes => _buffer.Count;

        /// <summary>
        /// Decodes all complete HDLC frames. Each flag ends one frame and starts the next, so shared and doubled
        /// flags are accepted. Empty frames, frames with an invalid CRC and incomplete records are skipped.
        /// </summary>
        public void Decode(ArraySegment<byte> data, List<CanSubRecord> records)
        {
            for (var i = 0; i < data.Count; i++) _buffer.Add(data.Array![data.Offset + i]);
            var consumed = 0;
            while (true)
            {
                var start = _buffer.IndexOf(Boundary, consumed);
                if (start < 0)
                {
                    consumed = _buffer.Count; // bytes outside a frame are noise
                    break;
                }
                var end = _buffer.IndexOf(Boundary, start + 1);
                if (end < 0)
                {
                    consumed = start;
                    break;
                }
                DecodeFrame(start + 1, end, records);
                consumed = end; // the closing flag can also open the next frame
            }
            _buffer.RemoveRange(0, consumed);
            // A start flag that never gets its closing flag must not grow the buffer without limit: drop the
            // unterminated frame and resynchronise on the next flag.
            if (_buffer.Count > MaxPendingBytes) _buffer.Clear();
        }

        private void DecodeFrame(int from, int to, List<CanSubRecord> records)
        {
            var p = new List<byte>(to - from);
            for (var i = from; i < to; i++)
            {
                var b = _buffer[i];
                if (b == Escape)
                {
                    if (++i == to) return;
                    b = (byte)(_buffer[i] ^ 0x20);
                }
                p.Add(b);
            }
            if (p.Count < 4) return;
            var n = p.Count - 4;
            var crc = (uint)(p[n] << 24 | p[n + 1] << 16 | p[n + 2] << 8 | p[n + 3]);
            if (Crc32(p, n) != crc) return;

            var offset = 0;
            while (offset < n)
            {
                var size = DecodeRecord(p, offset, n, records);
                if (size <= 0) return; // malformed: drop the rest of this frame
                offset += size;
            }
        }

        private static int DecodeRecord(List<byte> p, int offset, int end, List<CanSubRecord> records)
        {
            if (end - offset < HeaderSize) return 0;
            ulong timestamp = 0;
            for (var i = 0; i < 6; i++) timestamp = timestamp << 8 | p[offset + i];
            var flags = p[offset + 6];
            if ((flags & 0xE0) == 0x20)
            {
                records.Add(new CanSubRecord(timestamp, 0, false, false, false, false, false, [], flags & 0x1F));
                return HeaderSize;
            }

            var pos = offset + HeaderSize;
            if (end - pos < 2) return 0;
            var extended = (p[pos] & 0x80) != 0;
            int id;
            if (extended)
            {
                if (end - pos < 4) return 0;
                id = (p[pos] & 0x1F) << 24 | p[pos + 1] << 16 | p[pos + 2] << 8 | p[pos + 3];
                pos += 4;
            }
            else
            {
                id = (p[pos] << 8 | p[pos + 1]) & 0x7FF;
                pos += 2;
            }

            var fd = (flags & FlagFdf) != 0;
            var rtrBrs = (flags & FlagRtrBrs) != 0;
            var dlc = (byte)(flags & 0x0F);
            var len = fd ? CanFrame.DlcToLen(dlc) : rtrBrs ? 0 : Math.Min((int)dlc, 8);
            if (end - pos < len) return 0;
            var data = new byte[len];
            p.CopyTo(pos, data, 0, len);
            records.Add(new CanSubRecord(timestamp, id, extended, fd, rtrBrs, fd && (flags & FlagEsi) != 0,
                (flags & FlagTx) != 0, data));
            return pos + len - offset;
        }
    }
}
