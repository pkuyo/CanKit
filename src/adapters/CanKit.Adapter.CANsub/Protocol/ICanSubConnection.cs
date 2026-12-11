using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace CanKit.Adapter.CANsub.Protocol;

/// <summary>What <see cref="CanSubBus"/> needs from the connection to the device.</summary>
internal interface ICanSubConnection : IDisposable
{
    void Open(string phyJson, IReadOnlyList<string> filtersJson);

    string Get(string path);

    Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer);

    Task SendAsync(byte[] data, CancellationToken token);

    Task CloseOutputAsync();

    void AbortQueued();

    void Abort();
}
