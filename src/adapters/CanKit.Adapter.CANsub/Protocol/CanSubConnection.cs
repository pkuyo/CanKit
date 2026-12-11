using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CanKit.Adapter.CANsub.Protocol;

/// <summary>
/// REST API and channel WebSocket of a CANsub, over TLS verified against the CANsub root certificate.
/// The device certificate names the device hostnames, so for an IP address only the chain is verified.
/// </summary>
internal sealed class CanSubConnection : ICanSubConnection
{
    private const string ApiVersion = "05.00";
    private static readonly TimeSpan NetTimeout = TimeSpan.FromSeconds(3);

    /// <summary>CANsub root certificate (also in the CANsub documentation).</summary>
    private const string RootCertificateBase64 =
        "MIIBkDCCATegAwIBAgIUXNdJNtJWKeOF1jo//9d5b4ogt8MwCgYIKoZIzj0EAwIw" +
        "FjEUMBIGA1UEAwwLQ0FOc3ViIHJvb3QwHhcNMjYwNDIxMDQ1NDQwWhcNNDYwNDE2" +
        "MDQ1NDQwWjAWMRQwEgYDVQQDDAtDQU5zdWIgcm9vdDBZMBMGByqGSM49AgEGCCqG" +
        "SM49AwEHA0IABE/d9+b3ev4iv6R2K75IE+V+6Tiy7F0FZCOfh/XgcUDrHjGRFdG1" +
        "HM7g77ca+yBXebiZOLAhSaDgVghdF4nCLy6jYzBhMB0GA1UdDgQWBBQLrD8RSEnY" +
        "1TuXPi9/acQRBcMD9zAfBgNVHSMEGDAWgBQLrD8RSEnY1TuXPi9/acQRBcMD9zAP" +
        "BgNVHRMBAf8EBTADAQH/MA4GA1UdDwEB/wQEAwICBDAKBggqhkjOPQQDAgNHADBE" +
        "AiAknEW1MJy1PUO5I8T94ruNSqoFJ0aqrBXM8qBSEmWYhQIgc1wRS3jTucldvwKZ" +
        "yXf3o3Cmm+ebthFrKw7Bk5LtbkY=";

    /// <summary>Trusted root; tests replace it.</summary>
    internal static X509Certificate2 RootCertificate { get; set; } =
#if NET9_0_OR_GREATER
        X509CertificateLoader.LoadCertificate(Convert.FromBase64String(RootCertificateBase64));
#else
        new(Convert.FromBase64String(RootCertificateBase64));
#endif

    private readonly HttpClient _http;
#if NET7_0_OR_GREATER
    private readonly SocketsHttpHandler _handler;
#endif
    private readonly string _host;
    private readonly bool _isIp;
    private readonly int _channel;
    private ClientWebSocket? _ws;

    public CanSubConnection(string host, int port, int channel)
    {
        _host = port == 443 ? host : $"{host}:{port}";
        _isIp = IPAddress.TryParse(host, out _);
        _channel = channel;
#if NET7_0_OR_GREATER
        // Resolve the address once to IPv4: mDNS (.local) lookups can be slow, and the REST calls and the
        // WebSocket share one handler.
        IPAddress? address = null;
        _handler = new SocketsHttpHandler
        {
            ConnectTimeout = NetTimeout,
            ConnectCallback = async (context, token) =>
            {
                address ??= (await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, token)
                    .ConfigureAwait(false))
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? throw new InvalidOperationException($"No IPv4 address for {context.DnsEndPoint.Host}.");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    EnableKeepAlive(socket);
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token)
                        .ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            SslOptions =
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) => cert is not null && Validate(cert, errors)
            }
        };
        _http = new HttpClient(_handler, disposeHandler: false)
        {
            BaseAddress = new Uri($"https://{_host}/api/"),
            Timeout = NetTimeout
        };
#else
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) => cert is not null && Validate(cert, errors)
        };
        _http = new HttpClient(handler) { BaseAddress = new Uri($"https://{_host}/api/"), Timeout = NetTimeout };
        // TCP keep-alive on .NET Framework (REST and WebSocket share the service point); not available to this build
        // on .NET Core 3.1-7, where the WebSocket socket is not exposed.
        try { ServicePointManager.FindServicePoint(new Uri($"https://{_host}/")).SetTcpKeepAlive(true, 1000, 1000); }
        catch (PlatformNotSupportedException) { }
#endif
    }

#if NET7_0_OR_GREATER
    /// <summary>
    /// TCP keep-alive detects a lost connection (e.g. an unplugged cable) on a quiet bus; WebSocket keep-alive cannot
    /// be used (see <see cref="Open"/>). Same settings as python-can-cansub.
    /// </summary>
    private static void EnableKeepAlive(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 1);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
        try { socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3); }
        catch (SocketException) { /* older Windows: fixed at 10 probes */ }
    }
#endif

    private bool Validate(X509Certificate certificate, SslPolicyErrors errors)
    {
        if (!_isIp && (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return false;
        if ((errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return false;
        using var cert = new X509Certificate2(certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ExtraStore.Add(RootCertificate);
#if NET5_0_OR_GREATER
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(RootCertificate);
#else
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
#endif
        if (!chain.Build(cert)) return false;
        var anchor = chain.ChainElements[chain.ChainElements.Count - 1].Certificate;
        return anchor.RawData.SequenceEqual(RootCertificate.RawData);
    }

    public string Get(string path) => Request(HttpMethod.Get, path, null);

    public string Request(HttpMethod method, string path, string? json)
    {
        using var request = new HttpRequestMessage(method, path.TrimStart('/'));
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = _http.SendAsync(request).ConfigureAwait(false).GetAwaiter().GetResult();
        var body = response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"CANsub {method} /api/{path.TrimStart('/')} failed: {(int)response.StatusCode} {response.ReasonPhrase}");
        }
        return body;
    }

    /// <summary>
    /// Checks the API version and that the channel is free, replaces filters and periodic transmissions left by
    /// a previous client, configures the channel and connects the channel WebSocket, which opens it.
    /// </summary>
    public void Open(string phyJson, IReadOnlyList<string> filtersJson)
    {
        var version = Get("version").Trim().Trim('"');
        if (version != ApiVersion)
            throw new InvalidOperationException($"Unsupported CANsub API version '{version}'.");

        var ch = $"can/{_channel}";
        var state = JsonString(Get(ch), "state");
        if (state != "stopped")
            throw new InvalidOperationException($"CANsub channel {_channel} cannot be opened (state: {state}).");

        foreach (var kind in new[] { "filter", "transmit" })
        {
            foreach (var id in JsonIntArray(Get($"{ch}/{kind}")))
                Request(HttpMethod.Delete, $"{ch}/{kind}/{id}", null);
        }
        foreach (var filter in filtersJson)
            Request(HttpMethod.Post, $"{ch}/filter", filter);
        Request(HttpMethod.Put, $"{ch}/phy", phyJson);

        var ws = new ClientWebSocket();
        // The default keep-alive sends unsolicited pongs, which make the CANsub close the channel.
        ws.Options.KeepAliveInterval = TimeSpan.Zero;
        var uri = new Uri($"wss://{_host}/api/can/{_channel}/ws");
        using var cts = new CancellationTokenSource(NetTimeout);
        try
        {
#if NET7_0_OR_GREATER
            ws.ConnectAsync(uri, new HttpMessageInvoker(_handler, disposeHandler: false), cts.Token)
                .ConfigureAwait(false).GetAwaiter().GetResult();
#else
            // This build also runs on .NET Core 3.1-7, whose ClientWebSocket has a per-connection callback and ignores
            // ServicePointManager; .NET Framework has only the global callback.
            var callback = typeof(ClientWebSocketOptions).GetProperty("RemoteCertificateValidationCallback");
            if (callback is not null)
                callback.SetValue(ws.Options, new RemoteCertificateValidationCallback(
                    (_, cert, _, errors) => cert is not null && Validate(cert, errors)));
            else
                LegacyValidation.Register(_host, this);
            ws.ConnectAsync(uri, cts.Token).ConfigureAwait(false).GetAwaiter().GetResult();
#endif
        }
        catch
        {
            ws.Dispose();
            throw;
        }
        _ws = ws;
    }

    public Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer) =>
        _ws!.ReceiveAsync(buffer, CancellationToken.None);

    public Task SendAsync(byte[] data, CancellationToken token) =>
        _ws!.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, true, token);

    /// <summary>
    /// Sends a WebSocket close: the device transmits the frames it has queued, closes the channel and confirms.
    /// </summary>
    public Task CloseOutputAsync() =>
        _ws!.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);

    /// <summary>Asks the device to discard the queued frames and complete the close.</summary>
    public void AbortQueued()
    {
        try { Request(HttpMethod.Delete, $"can/{_channel}/ws", null); } catch { /* best effort */ }
    }

    /// <summary>Closes the local WebSocket without a close handshake (last resort when a transmit is stalled).</summary>
    public void Abort() => _ws?.Abort();

    public void Dispose()
    {
        _ws?.Dispose();
        _http.Dispose();
#if NET7_0_OR_GREATER
        _handler.Dispose();
#endif
#if !NET7_0_OR_GREATER
        LegacyValidation.Unregister(_host, this);
#endif
    }

    // The device API returns small, flat JSON documents.
    internal static string? JsonString(string json, string key)
    {
        var m = Regex.Match(json, $"\"{Regex.Escape(key)}\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value : null;
    }

    internal static long? JsonNumber(string json, string key)
    {
        var m = Regex.Match(json, $"\"{Regex.Escape(key)}\"\\s*:\\s*(-?\\d+)");
        return m.Success ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    internal static IEnumerable<long> JsonIntArray(string json) =>
        Regex.IsMatch(json, "^\\s*\\[[\\d,\\s]*\\]\\s*$")
            ? Regex.Matches(json, "\\d+").Cast<Match>().Select(m => long.Parse(m.Value, CultureInfo.InvariantCulture))
            : throw new FormatException($"Expected a JSON array of IDs, got: {json}");

#if !NET7_0_OR_GREATER
    /// <summary>
    /// .NET Framework's ClientWebSocket has no per-connection certificate callback; validate CANsub hosts in the
    /// global callback and leave other hosts to the previous callback or the default policy.
    /// </summary>
    internal static class LegacyValidation
    {
        /// <summary>Connections per host (e.g. one per channel); the newest one validates.</summary>
        private static readonly Dictionary<string, List<CanSubConnection>> Hosts = new(StringComparer.OrdinalIgnoreCase);
        private static bool _installed;

        public static void Register(string host, CanSubConnection connection)
        {
            lock (Hosts)
            {
                if (!Hosts.TryGetValue(host, out var connections)) Hosts[host] = connections = new List<CanSubConnection>();
                connections.Add(connection);
                if (_installed) return;
                var previous = ServicePointManager.ServerCertificateValidationCallback;
                ServicePointManager.ServerCertificateValidationCallback = (sender, cert, chain, errors) =>
                {
                    CanSubConnection? match = null;
                    if (sender is HttpWebRequest request)
                    {
                        match = Find(request.RequestUri.Authority);
                    }
                    if (match is not null) return cert is not null && match.Validate(cert, errors);
                    return previous?.Invoke(sender, cert, chain, errors) ?? errors == SslPolicyErrors.None;
                };
                _installed = true;
            }
        }

        /// <summary>Removes this connection; the host stays registered while another connection to it is open.</summary>
        public static void Unregister(string host, CanSubConnection connection)
        {
            lock (Hosts)
            {
                if (Hosts.TryGetValue(host, out var connections) && connections.Remove(connection) &&
                    connections.Count == 0)
                    Hosts.Remove(host);
            }
        }

        internal static CanSubConnection? Find(string host)
        {
            lock (Hosts) return Hosts.TryGetValue(host, out var connections) ? connections.LastOrDefault() : null;
        }
    }
#endif
}
