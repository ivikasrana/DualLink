using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DualLink.Core;

/// <summary>
/// Goes out through the phone's mobile data by tunnelling through ProxyApp's SOCKS5 server.
/// The hostname is sent to the phone so DNS is resolved on the cellular network.
/// </summary>
public sealed class PhoneLink(string name) : Link(name)
{
    public const string PairUser = "proxyapp";
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    private volatile PhoneEndpoint? endpoint;
    private volatile AdapterInfo? via;

    public PhoneEndpoint? Endpoint
    {
        get => endpoint;
        set => endpoint = value;
    }

    /// <summary>
    /// PC adapter that reaches the phone (hotspot Wi-Fi or USB tether). Sockets are bound and pinned to it,
    /// so they never follow the virtual NIC's catch-all routes or a better-metric adapter. Null = OS routing.
    /// </summary>
    public AdapterInfo? Via
    {
        get => via;
        set => via = value;
    }

    /// <summary>Explanation shown when the phone does not answer (e.g. "not on any of this PC's networks").</summary>
    public string? RouteNote { get; set; }

    /// <summary>No adapter of this PC can reach the phone's (private) address: fail at once, don't route it.</summary>
    public bool Unroutable { get; set; }

    public override bool Configured => endpoint is { Host.Length: > 0 };

    public override async Task<Socket> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var ep = endpoint ?? throw new LinkConnectException("Phone not set", linkFault: true);
        if (Unroutable)
            throw new LinkConnectException($"Phone {ep.Host} is not on any of this PC's networks", linkFault: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HandshakeTimeout);
        var token = timeout.Token;

        Socket socket;
        try
        {
            socket = await OpenAsync(ep, token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new LinkConnectException($"Phone {ep.Host}:{ep.SocksPort} unreachable{ViaText()}", linkFault: true, e);
        }
        try
        {
            socket.NoDelay = true;
            try
            {
                await HandshakeAsync(socket, ep, host, port, token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SocketException or IOException or OperationCanceledException
                                      && !ct.IsCancellationRequested)
            {
                throw new LinkConnectException($"Phone handshake failed: {e.Message}", linkFault: true, e);
            }
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>TCP connection to the phone's SOCKS port, pinned to <see cref="Via"/> when set.</summary>
    private async Task<Socket> OpenAsync(PhoneEndpoint ep, CancellationToken ct)
    {
        var adapter = via;
        if (adapter != null && !IPAddress.TryParse(ep.Host, out _))
        {
            // A hostname: resolve it first so the socket can be bound to the adapter's address family.
            var resolved = await Dns.GetHostAddressesAsync(ep.Host, ct).ConfigureAwait(false);
            var match = resolved.FirstOrDefault(a => a.AddressFamily == adapter.Address.AddressFamily);
            if (match != null) return await OpenAsync(ep with { Host = match.ToString() }, ct).ConfigureAwait(false);
            adapter = null;
        }
        if (adapter != null && IPAddress.TryParse(ep.Host, out var ip) && ip.AddressFamily == adapter.Address.AddressFamily)
        {
            var pinned = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                DirectLink.PinToInterface(pinned, adapter);
                pinned.Bind(new IPEndPoint(adapter.Address, 0));
                await pinned.ConnectAsync(new IPEndPoint(ip, ep.SocksPort), ct).ConfigureAwait(false);
                return pinned;
            }
            catch
            {
                pinned.Dispose();
                throw;
            }
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(ep.Host, ep.SocksPort, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private string ViaText() => via is { } a ? $" via {a.Name} ({a.Address})" : "";

    private static async Task HandshakeAsync(Socket socket, PhoneEndpoint ep, string host, int port, CancellationToken ct)
    {
        var hasKey = !string.IsNullOrEmpty(ep.Key);
        byte[] greeting = hasKey ? [5, 2, 0, 2] : [5, 1, 0];
        await SendAsync(socket, greeting, ct).ConfigureAwait(false);
        var choice = await ReadAsync(socket, 2, ct).ConfigureAwait(false);
        if (choice[0] != 5) throw new IOException("Not a SOCKS5 server");
        switch (choice[1])
        {
            case 0:
                break;
            case 2 when hasKey:
                var user = Encoding.UTF8.GetBytes(PairUser);
                var pass = Encoding.UTF8.GetBytes(ep.Key!);
                var auth = new byte[3 + user.Length + pass.Length];
                auth[0] = 1;
                auth[1] = (byte)user.Length;
                user.CopyTo(auth, 2);
                auth[2 + user.Length] = (byte)pass.Length;
                pass.CopyTo(auth, 3 + user.Length);
                await SendAsync(socket, auth, ct).ConfigureAwait(false);
                var status = await ReadAsync(socket, 2, ct).ConfigureAwait(false);
                if (status[1] != 0) throw new LinkConnectException("Phone rejected the pairing key", linkFault: true);
                break;
            case 2:
                throw new LinkConnectException("Phone requires a pairing key", linkFault: true);
            default:
                throw new LinkConnectException("Phone refused the auth methods", linkFault: true);
        }

        var request = new List<byte> { 5, 1, 0 };
        if (IPAddress.TryParse(host, out var ip))
        {
            request.Add(ip.AddressFamily == AddressFamily.InterNetwork ? (byte)1 : (byte)4);
            request.AddRange(ip.GetAddressBytes());
        }
        else
        {
            var name = Encoding.ASCII.GetBytes(host);
            if (name.Length > 255) throw new LinkConnectException("Hostname too long", linkFault: false);
            request.Add(3);
            request.Add((byte)name.Length);
            request.AddRange(name);
        }
        request.Add((byte)(port >> 8));
        request.Add((byte)port);
        await SendAsync(socket, request.ToArray(), ct).ConfigureAwait(false);

        var head = await ReadAsync(socket, 4, ct).ConfigureAwait(false);
        var rest = head[3] switch
        {
            1 => 4 + 2,
            4 => 16 + 2,
            3 => (await ReadAsync(socket, 1, ct).ConfigureAwait(false))[0] + 2,
            _ => throw new IOException("Bad SOCKS5 reply"),
        };
        await ReadAsync(socket, rest, ct).ConfigureAwait(false);
        if (head[1] != 0)
        {
            // ProxyApp: 4 = DNS failed, 5 = connect failed (could be the target or mobile data being down).
            throw new LinkConnectException($"Phone could not reach {host}:{port} (SOCKS code {head[1]})", linkFault: false);
        }
    }

    public override async Task<bool> ProbeAsync(CancellationToken ct)
    {
        var ep = endpoint;
        if (ep is not { Host.Length: > 0 })
        {
            Status = "Phone not set";
            return false;
        }
        if (Unroutable)
        {
            Status = $"Phone {ep.Host} not reachable" + (string.IsNullOrEmpty(RouteNote) ? "" : $" - {RouteNote}");
            return false;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            using var socket = await OpenAsync(ep, timeout.Token).ConfigureAwait(false);
            Status = $"Phone {ep.Host}:{ep.SocksPort}{ViaText()}";
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            var note = RouteNote;
            Status = $"Phone {ep.Host} not reachable{ViaText()}" + (string.IsNullOrEmpty(note) ? "" : $" - {note}");
            return false;
        }
    }

    private static async Task SendAsync(Socket socket, byte[] data, CancellationToken ct)
    {
        var sent = 0;
        while (sent < data.Length)
            sent += await socket.SendAsync(data.AsMemory(sent), SocketFlags.None, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadAsync(Socket socket, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("Phone closed the connection");
            read += n;
        }
        return buffer;
    }
}

public sealed record PhoneEndpoint(string Host, int SocksPort, string? Key);
