#if FAKE
using System.Collections.Concurrent;
using CanKit.Core.Exceptions;

namespace CanKit.Adapter.Ixxat.Native;

internal sealed class VciChannel : IDisposable
{
    private static readonly object Gate = new();
    private static readonly VciChannel?[] Channels = new VciChannel?[2];
    private readonly BlockingCollection<VciMessage> _queue = new();
    private readonly int _index;

    public static IEnumerable<(int Device, int Channel, string Name)> Discover()
        => [(0, 0, "Fake VCI"), (0, 1, "Fake VCI")];

    public VciChannel(IxxatBusOptions options, VciTiming timing)
    {
        _index = options.ChannelIndex;
        lock (Gate)
        {
            if (options.DeviceIndex != 0 || _index is < 0 or > 1 || Channels[_index] != null)
                throw new CanBusCreationException("Ixxat channel unavailable.");
            Channels[_index] = this;
        }
    }

    public nint Handle => _index + 1;
    public double TicksPerUnit => TimeSpan.TicksPerMillisecond;

    public bool TryWrite(VciMessage msg, uint timeout)
    {
        lock (Gate)
        {
            msg.Time = unchecked((uint)Environment.TickCount);
            if (msg.IsEcho) _queue.Add(msg);
            msg.Flags &= 0xDF;
            Channels[1 - _index]?._queue.Add(msg);
            return true;
        }
    }

    internal static void Inject(int channel, VciMessage message)
    {
        lock (Gate)
        {
            (Channels[channel] ?? throw new InvalidOperationException("Fake VCI channel is not open."))
                ._queue.Add(message);
        }
    }

    public bool TryRead(out VciMessage msg) => _queue.TryTake(out msg, 20);

    public void Clear(Action<VciMessage> onDiscard)
    {
        while (_queue.TryTake(out var message))
            onDiscard(message);
    }

    public void Reset(Action<VciMessage> onDiscard) => Clear(onDiscard);

    public void Dispose()
    {
        lock (Gate)
        {
            Channels[_index] = null;
            _queue.Dispose();
        }
    }
}
#endif
