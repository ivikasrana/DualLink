using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace DualLink.Core;

/// <summary>
/// Listens on 127.0.0.1 and speaks both HTTP proxy (CONNECT + absolute-URI requests) and SOCKS5
/// on the same port. Every accepted connection is handed to the <see cref="Balancer"/>.
/// </summary>
public sealed class LocalProxy : IAsyncDisposable
{
    private const int MaxHeaderBytes = 64 * 1024;
    private const int BufferSize = 128 * 1024;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

    private readonly Balancer balancer;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop = new();
    private readonly HashSet<Socket> clients = [];
    /// <summary>Relayed TCP connections and the link each one uses (oldest first), for rebalancing.</summary>
    private readonly Dictionary<Socket, (Link Link, long Order)> relayed = [];
    private long order;
    private readonly Lock gate = new();
    private Task? acceptLoop;

    public LocalProxy(Balancer balancer, int port, IPAddress? bind = null)
    {
        this.balancer = balancer;
        listener = new TcpListener(bind ?? IPAddress.Loopback, port);
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public int ClientCount { get { lock (gate) return clients.Count; } }
    public event Action<string>? Log;

    public void Start()
    {
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
        listener.Start(512);
        acceptLoop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptSocketAsync(stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }
            client.NoDelay = true;
            lock (gate) clients.Add(client);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(Socket client)
    {
        Socket? upstream = null;
        Link.Lease? lease = null;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            handshake.CancelAfter(HandshakeTimeout);
            var first = new byte[1];
            if (await client.ReceiveAsync(first, SocketFlags.None, handshake.Token).ConfigureAwait(false) == 0) return;

            ReadOnlyMemory<byte> pending;
            string target;
            if (first[0] == 5)
            {
                (upstream, lease, target) = await Socks5Async(client, handshake.Token).ConfigureAwait(false);
                pending = ReadOnlyMemory<byte>.Empty;
            }
            else
            {
                (upstream, lease, pending, target) = await HttpAsync(client, first[0], handshake.Token).ConfigureAwait(false);
            }
            if (upstream == null || lease == null) return;
            Log?.Invoke($"{target} -> {lease.Link.Name}");
            lock (gate) relayed[client] = (lease.Link, ++order);

            if (!pending.IsEmpty)
            {
                await SendAllAsync(upstream, pending, stop.Token).ConfigureAwait(false);
                lease.Link.AddUp(pending.Length);
            }
            await RelayAsync(client, upstream, lease.Link).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException
                                      or ObjectDisposedException)
        {
        }
        catch (Exception e)
        {
            Log?.Invoke($"Proxy error: {e.Message}");
        }
        finally
        {
            lock (gate) relayed.Remove(client);
            lease?.Dispose();
            upstream?.Dispose();
            client.Dispose();
            lock (gate) clients.Remove(client);
        }
    }

    /// <summary>
    /// Closes the connections a link holds beyond its weighted share (newest first), so the apps reconnect
    /// and the balancer places them by the current weights. Apps keep connections open for minutes, so
    /// without this a newly added link or a new weight only affects connections opened later.
    /// Returns how many were closed.
    /// </summary>
    public int Rebalance(Func<Link, bool> usable)
    {
        List<Socket> close = [];
        lock (gate)
        {
            var byLink = relayed.GroupBy(kv => kv.Value.Link).ToDictionary(g => g.Key,
                g => g.OrderByDescending(kv => kv.Value.Order).Select(kv => kv.Key).ToList());
            var targets = balancer.Links.Where(l => usable(l) && l.Weight > 0).ToList();
            var total = relayed.Count;
            var weight = targets.Sum(l => l.Weight);
            foreach (var (link, sockets) in byLink)
            {
                var share = targets.Contains(link) && weight > 0 ? (int)Math.Ceiling(total * link.Weight / weight) : 0;
                close.AddRange(sockets.Take(Math.Max(0, sockets.Count - share)));
            }
            foreach (var socket in close) relayed.Remove(socket);
        }
        foreach (var socket in close)
        {
            try
            {
                socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
            }
            socket.Dispose();
        }
        return close.Count;
    }

    // ---------------- SOCKS5 (inbound, no auth, CONNECT only) ----------------

    private async Task<(Socket?, Link.Lease?, string)> Socks5Async(Socket client, CancellationToken ct)
    {
        var count = (await ReadExactAsync(client, 1, ct).ConfigureAwait(false))[0];
        var methods = await ReadExactAsync(client, count, ct).ConfigureAwait(false);
        if (!methods.Contains((byte)0))
        {
            await SendAllAsync(client, new byte[] { 5, 0xFF }, ct).ConfigureAwait(false);
            return (null, null, "");
        }
        await SendAllAsync(client, new byte[] { 5, 0 }, ct).ConfigureAwait(false);

        var head = await ReadExactAsync(client, 4, ct).ConfigureAwait(false);
        string host;
        switch (head[3])
        {
            case 1:
                host = new IPAddress(await ReadExactAsync(client, 4, ct).ConfigureAwait(false)).ToString();
                break;
            case 4:
                host = new IPAddress(await ReadExactAsync(client, 16, ct).ConfigureAwait(false)).ToString();
                break;
            case 3:
                var len = (await ReadExactAsync(client, 1, ct).ConfigureAwait(false))[0];
                host = Encoding.ASCII.GetString(await ReadExactAsync(client, len, ct).ConfigureAwait(false));
                break;
            default:
                await SocksReplyAsync(client, 8, ct).ConfigureAwait(false);
                return (null, null, "");
        }
        var portBytes = await ReadExactAsync(client, 2, ct).ConfigureAwait(false);
        var port = (portBytes[0] << 8) | portBytes[1];
        if (head[1] == 3)
        {
            // UDP ASSOCIATE: lives as long as this TCP connection, not bound by the handshake timeout.
            await UdpAssociateAsync(client).ConfigureAwait(false);
            return (null, null, "");
        }
        if (head[1] != 1)
        {
            await SocksReplyAsync(client, 7, ct).ConfigureAwait(false); // command not supported (BIND)
            return (null, null, "");
        }

        try
        {
            var (socket, lease) = await balancer.ConnectAsync(host, port, ct).ConfigureAwait(false);
            await SocksReplyAsync(client, 0, ct).ConfigureAwait(false);
            return (socket, lease, $"{host}:{port}");
        }
        catch (LinkConnectException e)
        {
            Log?.Invoke($"{host}:{port} failed: {e.Message}");
            await SocksReplyAsync(client, 5, ct).ConfigureAwait(false);
            return (null, null, "");
        }
    }

    // ---------------- SOCKS5 UDP ASSOCIATE ----------------

    /// <summary>
    /// Relays UDP (DNS, QUIC, games...) for SOCKS5 clients such as the virtual NIC. UDP is not balanced:
    /// it always leaves through the LAN adapter, because ProxyApp's UDP support is unknown and a UDP flow
    /// cannot fail over mid-stream anyway.
    /// </summary>
    private async Task UdpAssociateAsync(Socket client)
    {
        var lans = balancer.Links.OfType<DirectLink>().ToList();
        var direct = lans.FirstOrDefault(l => l.Available) ?? lans.FirstOrDefault();
        Socket outbound;
        try
        {
            outbound = direct?.CreateUdpSocket() ?? throw new LinkConnectException("No LAN link", linkFault: true);
        }
        catch (Exception e) when (e is LinkConnectException or SocketException)
        {
            Log?.Invoke($"UDP associate failed: {e.Message}");
            await SocksReplyAsync(client, 1, stop.Token).ConfigureAwait(false);
            return;
        }

        var clientIp = ((IPEndPoint)client.RemoteEndPoint!).Address;
        var relay = new Socket(clientIp.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        try
        {
            relay.Bind(new IPEndPoint(clientIp, 0));
            var bound = (IPEndPoint)relay.LocalEndPoint!;
            var reply = new byte[] { 5, 0, 0 }.Concat(AddressBytes(bound)).ToArray();
            await SendAllAsync(client, reply, cts.Token).ConfigureAwait(false);

            var peer = new StrongBox<IPEndPoint?>(null);
            var tasks = new[]
            {
                WaitForCloseAsync(client, cts.Token),
                UdpUpAsync(relay, outbound, clientIp, peer, direct!, cts.Token),
                UdpDownAsync(outbound, relay, peer, direct!, cts.Token),
            };
            await Task.WhenAny(tasks).ConfigureAwait(false);
            await cts.CancelAsync().ConfigureAwait(false);
            relay.Dispose();
            outbound.Dispose();
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                // Expected: the sockets were closed under the loops.
            }
        }
        finally
        {
            relay.Dispose();
            outbound.Dispose();
        }
    }

    private static async Task WaitForCloseAsync(Socket control, CancellationToken ct)
    {
        var sink = new byte[64];
        while (await control.ReceiveAsync(sink, SocketFlags.None, ct).ConfigureAwait(false) > 0)
        {
        }
    }

    private static async Task UdpUpAsync(Socket relay, Socket outbound, IPAddress clientIp,
        StrongBox<IPEndPoint?> peer, Link link, CancellationToken ct)
    {
        var buffer = new byte[65536];
        EndPoint any = new IPEndPoint(clientIp.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (true)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await relay.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
            {
                continue; // Windows reports ICMP port unreachable from an earlier send this way.
            }
            var from = (IPEndPoint)r.RemoteEndPoint;
            if (!from.Address.Equals(clientIp)) continue; // only the client that asked for the association
            peer.Value = from;

            if (!TryParseUdpHeader(buffer.AsSpan(0, r.ReceivedBytes), out var host, out var port, out var offset))
                continue;
            IPAddress? target;
            if (!IPAddress.TryParse(host, out target))
            {
                try
                {
                    target = (await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false))
                        .FirstOrDefault(a => a.AddressFamily == outbound.AddressFamily);
                }
                catch (SocketException)
                {
                    continue;
                }
            }
            if (target == null || target.AddressFamily != outbound.AddressFamily) continue;
            try
            {
                var payload = buffer.AsMemory(offset, r.ReceivedBytes - offset);
                await outbound.SendToAsync(payload, SocketFlags.None, new IPEndPoint(target, port), ct)
                    .ConfigureAwait(false);
                link.AddUp(payload.Length);
            }
            catch (SocketException)
            {
                // Unreachable destination: drop the datagram like a router would.
            }
        }
    }

    private static async Task UdpDownAsync(Socket outbound, Socket relay, StrongBox<IPEndPoint?> peer, Link link,
        CancellationToken ct)
    {
        var buffer = new byte[65536];
        EndPoint any = new IPEndPoint(outbound.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (true)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await outbound.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
            {
                continue;
            }
            if (peer.Value is not { } to) continue;
            var header = new byte[] { 0, 0, 0 }.Concat(AddressBytes((IPEndPoint)r.RemoteEndPoint)).ToArray();
            var packet = new byte[header.Length + r.ReceivedBytes];
            header.CopyTo(packet, 0);
            buffer.AsSpan(0, r.ReceivedBytes).CopyTo(packet.AsSpan(header.Length));
            await relay.SendToAsync(packet, SocketFlags.None, to, ct).ConfigureAwait(false);
            link.AddDown(r.ReceivedBytes);
        }
    }

    /// <summary>SOCKS5 UDP request header: RSV(2) FRAG(1) ATYP(1) DST.ADDR DST.PORT DATA. Fragments are dropped.</summary>
    internal static bool TryParseUdpHeader(ReadOnlySpan<byte> data, out string host, out int port, out int offset)
    {
        host = "";
        port = 0;
        offset = 0;
        if (data.Length < 4 || data[2] != 0) return false;
        int addrEnd;
        switch (data[3])
        {
            case 1:
                addrEnd = 8;
                if (data.Length < addrEnd + 2) return false;
                host = new IPAddress(data[4..8]).ToString();
                break;
            case 4:
                addrEnd = 20;
                if (data.Length < addrEnd + 2) return false;
                host = new IPAddress(data[4..20]).ToString();
                break;
            case 3:
                if (data.Length < 5) return false;
                addrEnd = 5 + data[4];
                if (data.Length < addrEnd + 2) return false;
                host = Encoding.ASCII.GetString(data[5..addrEnd]);
                break;
            default:
                return false;
        }
        port = (data[addrEnd] << 8) | data[addrEnd + 1];
        offset = addrEnd + 2;
        return true;
    }

    /// <summary>ATYP + address + port, as used in SOCKS5 replies and UDP headers.</summary>
    private static byte[] AddressBytes(IPEndPoint ep)
    {
        var address = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
        var bytes = address.GetAddressBytes();
        var result = new byte[1 + bytes.Length + 2];
        result[0] = (byte)(bytes.Length == 4 ? 1 : 4);
        bytes.CopyTo(result, 1);
        result[^2] = (byte)(ep.Port >> 8);
        result[^1] = (byte)ep.Port;
        return result;
    }

    private static Task SocksReplyAsync(Socket client, byte code, CancellationToken ct) =>
        SendAllAsync(client, new byte[] { 5, code, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);

    // ---------------- HTTP proxy ----------------

    private async Task<(Socket?, Link.Lease?, ReadOnlyMemory<byte>, string)> HttpAsync(Socket client, byte first,
        CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        buffer[0] = first;
        var length = 1;
        int headerEnd;
        while ((headerEnd = IndexOfHeaderEnd(buffer.AsSpan(0, length))) < 0)
        {
            if (length == buffer.Length)
            {
                await HttpErrorAsync(client, 431, "Request Header Fields Too Large", ct).ConfigureAwait(false);
                return (null, null, default, "");
            }
            var n = await client.ReceiveAsync(buffer.AsMemory(length), SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) return (null, null, default, "");
            length += n;
        }

        var headerText = Encoding.Latin1.GetString(buffer, 0, headerEnd);
        var leftover = buffer.AsMemory(headerEnd + 4, length - headerEnd - 4);
        var lines = headerText.Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length != 3)
        {
            await HttpErrorAsync(client, 400, "Bad Request", ct).ConfigureAwait(false);
            return (null, null, default, "");
        }
        var (method, target, version) = (parts[0], parts[1], parts[2]);

        if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            if (!HostPort.TryParse(target, 443, out var host, out var port))
            {
                await HttpErrorAsync(client, 400, "Bad Request", ct).ConfigureAwait(false);
                return (null, null, default, "");
            }
            var connected = await TryConnectAsync(client, host, port, ct).ConfigureAwait(false);
            if (connected == null) return (null, null, default, "");
            await SendAllAsync(client, "HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray(), ct)
                .ConfigureAwait(false);
            return (connected.Value.Socket, connected.Value.Lease, leftover, $"{host}:{port}");
        }

        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp)
        {
            await HttpErrorAsync(client, 400, "Bad Request", ct).ConfigureAwait(false);
            return (null, null, default, "");
        }
        var plain = await TryConnectAsync(client, uri.IdnHost, uri.Port, ct).ConfigureAwait(false);
        if (plain == null) return (null, null, default, "");

        // Rewrite to origin form, drop proxy headers, one request per upstream connection.
        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(version).Append("\r\n");
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Keep-Alive:", StringComparison.OrdinalIgnoreCase)) continue;
            sb.Append(line).Append("\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");
        var head = Encoding.Latin1.GetBytes(sb.ToString());
        var pending = new byte[head.Length + leftover.Length];
        head.CopyTo(pending, 0);
        leftover.CopyTo(pending.AsMemory(head.Length));
        return (plain.Value.Socket, plain.Value.Lease, pending, $"{uri.IdnHost}:{uri.Port}");
    }

    private async Task<(Socket Socket, Link.Lease Lease)?> TryConnectAsync(Socket client, string host, int port,
        CancellationToken ct)
    {
        try
        {
            return await balancer.ConnectAsync(host, port, ct).ConfigureAwait(false);
        }
        catch (LinkConnectException e)
        {
            Log?.Invoke($"{host}:{port} failed: {e.Message}");
            await HttpErrorAsync(client, 502, "Bad Gateway", ct).ConfigureAwait(false);
            return null;
        }
    }

    private static Task HttpErrorAsync(Socket client, int code, string reason, CancellationToken ct) =>
        SendAllAsync(client,
            Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);

    private static int IndexOfHeaderEnd(ReadOnlySpan<byte> data) => data.IndexOf("\r\n\r\n"u8);

    // ---------------- Relay ----------------

    private async Task RelayAsync(Socket client, Socket upstream, Link link)
    {
        var up = PumpAsync(client, upstream, link.AddUp);
        var down = PumpAsync(upstream, client, link.AddDown);
        var firstDone = await Task.WhenAny(up, down).ConfigureAwait(false);
        if (firstDone.IsFaulted || firstDone.IsCanceled)
        {
            client.Dispose();
            upstream.Dispose();
        }
        try
        {
            await Task.WhenAll(up, down).ConfigureAwait(false);
        }
        catch
        {
            // Either side reset; both sockets get disposed by the caller.
        }
    }

    private async Task PumpAsync(Socket from, Socket to, Action<int> count)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                var n = await from.ReceiveAsync(buffer, SocketFlags.None, stop.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    try
                    {
                        to.Shutdown(SocketShutdown.Send);
                    }
                    catch (SocketException)
                    {
                    }
                    return;
                }
                await SendAllAsync(to, buffer.AsMemory(0, n), stop.Token).ConfigureAwait(false);
                count(n);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ---------------- helpers ----------------

    private static async Task SendAllAsync(Socket socket, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        while (!data.IsEmpty)
        {
            var n = await socket.SendAsync(data, SocketFlags.None, ct).ConfigureAwait(false);
            data = data[n..];
        }
    }

    private static async Task<byte[]> ReadExactAsync(Socket socket, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("Client closed");
            read += n;
        }
        return buffer;
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener.Stop();
        Socket[] open;
        lock (gate) open = [.. clients];
        foreach (var s in open) s.Dispose();
        if (acceptLoop != null)
        {
            try
            {
                await acceptLoop.ConfigureAwait(false);
            }
            catch
            {
            }
        }
        stop.Dispose();
    }
}

public static class HostPort
{
    /// <summary>Parses "host:port", "[v6]:port" or "host".</summary>
    public static bool TryParse(string text, int defaultPort, out string host, out int port)
    {
        host = "";
        port = defaultPort;
        text = text.Trim();
        if (text.Length == 0) return false;
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close < 0) return false;
            host = text[1..close];
            var rest = text[(close + 1)..];
            if (rest.StartsWith(':') && !int.TryParse(rest[1..], out port)) return false;
        }
        else
        {
            var colon = text.LastIndexOf(':');
            if (colon > 0 && text.IndexOf(':') == colon)
            {
                host = text[..colon];
                if (!int.TryParse(text[(colon + 1)..], out port)) return false;
            }
            else
            {
                host = text;
            }
        }
        return host.Length > 0 && port is > 0 and <= 65535;
    }
}
