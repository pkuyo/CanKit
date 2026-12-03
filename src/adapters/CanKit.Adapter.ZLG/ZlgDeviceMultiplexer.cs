using System;
using System.Collections.Concurrent;
using System.Threading;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core.Definitions;

namespace CanKit.Adapter.ZLG;

/// <summary>
/// Manages shared ZLG device across buses (使用引用计数在多总线间共享 ZLG 设备)。
/// </summary>
internal static class ZlgDeviceMultiplexer
{
    private static readonly ConcurrentDictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);

    private static string Key(DeviceType dt, uint index) => $"{dt.Id}|{index}";

    /// <summary>
    /// Acquire device lease by type/index (获取指定设备类型与索引的设备租约)。不存在时将创建并打开设备。
    /// 返回设备和引用计数
    /// </summary>
    public static (ICanDevice device, IDisposable lease) Acquire(DeviceType dt, uint index, Func<ICanDevice> createAndOpen)
    {
        var key = Key(dt, index);
        // Opening and closing one device is serialized: two first opens would otherwise both
        // open it natively and the loser would close the handle the winner keeps using.
        lock (Gate(key))
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.RefCount++;
                return (existing.Device, new DeviceLease(key, existing));
            }

            var entry = new Entry(createAndOpen());
            _map[key] = entry;
            return (entry.Device, new DeviceLease(key, entry));
        }
    }

    // One lock per device key. The set of keys is bounded by device type and index, so the
    // gates are kept for the lifetime of the process.
    private static readonly ConcurrentDictionary<string, object> _gates = new(StringComparer.OrdinalIgnoreCase);

    private static object Gate(string key) => _gates.GetOrAdd(key, static _ => new object());

    private sealed class Entry
    {
        public int RefCount;

        public Entry(ICanDevice device)
        {
            Device = device;
            RefCount = 1;
        }

        public ICanDevice Device { get; }
    }

    //引用计数
    private sealed class DeviceLease : IDisposable
    {
        private readonly string _key;
        private Entry? _entry;
        public DeviceLease(string key, Entry entry) { _key = key; _entry = entry; }

        public void Dispose()
        {
            var e = Interlocked.Exchange(ref _entry, null);
            if (e == null) return;
            lock (Gate(_key))
            {
                if (--e.RefCount > 0) return;
                // Close the device before the entry disappears, still under the device lock, so
                // a concurrent Acquire reopens it only after it is fully closed.
                try { e.Device.Dispose(); } catch { }
                _map.TryRemove(_key, out _);
            }
        }
    }
}
