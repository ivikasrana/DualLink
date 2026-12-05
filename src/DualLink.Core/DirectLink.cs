using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DualLink.Core;

/// <summary>
/// Goes out through the PC's own internet. The socket is bound to the chosen adapter's IPv4 address,
/// so Windows (strong host send model) uses that adapter's gateway even if the phone's tether adapter
/// has a lower route metric.
/// </summary>
public sealed class DirectLink(string name, Func<AdapterInfo?> adapter, bool requireAdapter = true,
    Func<IReadOnlyList<AdapterInfo>>? lanAdapters = null) : Link(name)
{
    private readonly Func<IReadOnlyList<AdapterInfo>> lanAdapters = lanAdapters ?? Adapters.List;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    public override bool Configured => !requireAdapter || adapter() != null;

    public AdapterInfo? Adapter => adapter();

    public override async Task<Socket> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var info = adapter();
        var local = info?.Address;
        if (local == null && requireAdapter)
            throw new LinkConnectException("No LAN adapter", linkFault: true);

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            }
            catch (SocketException e)
            {
                // "No such name / no record of that type" (e.g. Windows asking for the IPv6-only
                // ipv6.msftncsi.com) is an answer, not a broken link: it must not count as a failure.
                var answered = e.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData;
                throw new LinkConnectException($"DNS failed for {host}: {e.SocketErrorCode}", linkFault: false, e)
                {
                    Counts = !answered,
                };
            }
        }

        // A bound IPv4 socket can only reach IPv4 addresses.
        var candidates = addresses
            .Where(a => local == null || a.AddressFamily == local.AddressFamily)
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();
        if (candidates.Length == 0)
            throw new LinkConnectException($"No usable address for {host}", linkFault: false);

        Exception? last = null;
        var hard = false;
        foreach (var address in candidates)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                var via = info != null ? AdapterFor(info, address) : null;
                if (via != null)
                {
                    try
                    {
                        PinToInterface(socket, via);
                        socket.Bind(new IPEndPoint(via.Address, 0));
                    }
                    catch (SocketException e)
                    {
                        // Adapter address vanished (cable unplugged, DHCP change).
                        socket.Dispose();
                        throw new LinkConnectException($"Cannot bind {via.Address}: {e.SocketErrorCode}", linkFault: via == info, e);
                    }
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ConnectTimeout);
                await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token).ConfigureAwait(false);
                return socket;
            }
            catch (LinkConnectException)
            {
                throw;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                socket.Dispose();
                last = new TimeoutException($"Connect to {address}:{port} timed out");
            }
            catch (SocketException e)
            {
                socket.Dispose();
                last = e;
                // An unreachable private address is that host's problem, not the adapter's.
                hard |= !Balancer.IsPrivate(address) && e.SocketErrorCode is SocketError.NetworkUnreachable
                    or SocketError.NetworkDown or SocketError.AddressNotAvailable;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new LinkConnectException($"{host}:{port}: {Describe(last)}", hard, last);
    }

    internal AdapterInfo AdapterFor(AdapterInfo main, IPAddress target)
    {
        if (main.Contains(target) || !Balancer.IsPrivate(target)) return main;
        try
        {
            return Adapters.OnLink(lanAdapters(), target) ?? main;
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
        {
            return main;
        }
    }

    /// <summary>
    /// UDP socket that leaves through the LAN adapter (used for SOCKS5 UDP ASSOCIATE, e.g. DNS from the
    /// virtual NIC). Pinned like TCP sockets so it can never loop back into the virtual NIC.
    /// </summary>
    public Socket CreateUdpSocket()
    {
        var info = adapter();
        if (info == null && requireAdapter) throw new LinkConnectException("No LAN adapter", linkFault: true);
        var family = info?.Address.AddressFamily ?? AddressFamily.InterNetwork;
        var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (info != null) PinToInterface(socket, info);
            socket.Bind(new IPEndPoint(info?.Address ?? IPAddress.Any, 0));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private const int IpUnicastIf = 31; // IP_UNICAST_IF / IPV6_UNICAST_IF

    /// <summary>
    /// Binding the source address is not enough on Windows: if another adapter (the phone's Wi-Fi) has the
    /// better default route, Windows still sends through it. IP_UNICAST_IF forces the outgoing interface.
    /// </summary>
    internal static void PinToInterface(Socket socket, AdapterInfo info)
    {
        if (!OperatingSystem.IsWindows() || info.Index <= 0) return;
        if (socket.AddressFamily == AddressFamily.InterNetwork)
            // IPv4 takes the index in network byte order.
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IpUnicastIf,
                IPAddress.HostToNetworkOrder(info.Index));
        else
            socket.SetSocketOption(SocketOptionLevel.IPv6, (SocketOptionName)IpUnicastIf, info.Index);
    }

    public override async Task<bool> ProbeAsync(CancellationToken ct)
    {
        var info = adapter();
        if (info == null)
        {
            Status = requireAdapter ? "No LAN adapter" : "System default route";
            return !requireAdapter;
        }
        Status = $"{info.Name} ({info.Address}, if {info.Index})";
        // Cheap reachability check of the adapter's own gateway is not reliable (many routers drop it),
        // so only verify that the address is still assigned.
        await Task.CompletedTask.ConfigureAwait(false);
        return Adapters.HasAddress(info.Address);
    }

    private static string Describe(Exception? e) => e switch
    {
        SocketException s => s.SocketErrorCode.ToString(),
        null => "failed",
        _ => e.Message,
    };
}
