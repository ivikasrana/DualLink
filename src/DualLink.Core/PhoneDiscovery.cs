using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Web;

namespace DualLink.Core;

/// <summary>What ProxyApp reports at GET http://phone:8080/proxyapp/info.</summary>
public sealed record PhoneInfo(string Host, int HttpPort, int SocksPort, bool Auth, string Mode)
{
    /// <summary>PC adapter the phone answered on.</summary>
    public string? AdapterId { get; init; }
    public string? AdapterName { get; init; }
}

/// <summary>Contents of a ProxyApp pairing link: proxyapp://pair?h=&amp;p=&amp;s=&amp;m=&amp;k=</summary>
public sealed record PairLink(string Host, int HttpPort, int SocksPort, string Mode, string? Key)
{
    private const string Scheme = "proxyapp://pair?";

    public static PairLink? Parse(string? text)
    {
        text = text?.Trim();
        if (text == null || !text.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)) return null;
        var query = HttpUtility.ParseQueryString(text[Scheme.Length..]);
        var host = query["h"];
        if (string.IsNullOrWhiteSpace(host)) return null;
        if (!int.TryParse(query["p"], out var http) || http is < 1 or > 65535) return null;
        if (!int.TryParse(query["s"], out var socks) || socks is < 1 or > 65535) return null;
        var key = query["k"];
        return new PairLink(host, http, socks, query["m"] ?? "vpn", string.IsNullOrEmpty(key) ? null : key);
    }
}

public static class PhoneDiscovery
{
    public const int DefaultHttpPort = 8080;
    private const string InfoPath = "/proxyapp/info";
    private static readonly TimeSpan ScanConnectTimeout = TimeSpan.FromMilliseconds(800);
    private const int ScanParallel = 96;

    /// <summary>Asks one host for ProxyApp info. Returns null if nothing answers like ProxyApp.</summary>
    /// <param name="via">Adapter to pin the request to (so the virtual NIC routes cannot swallow it).</param>
    public static async Task<PhoneInfo?> ProbeAsync(string host, int httpPort, CancellationToken ct = default,
        AdapterInfo? via = null)
    {
        using var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) };
        if (via != null) handler.ConnectCallback = (ctx, token) => ConnectPinnedAsync(ctx.DnsEndPoint, via, token);
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
        var hostPart = IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{host}]"
            : host;
        try
        {
            var body = await http.GetStringAsync($"http://{hostPart}:{httpPort}{InfoPath}", ct).ConfigureAwait(false);
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (!root.TryGetProperty("app", out var app) || app.GetString() != "proxyapp") return null;
            return new PhoneInfo(
                host,
                root.TryGetProperty("http", out var h) ? h.GetInt32() : httpPort,
                root.TryGetProperty("socks", out var s) ? s.GetInt32() : 1080,
                root.TryGetProperty("auth", out var a) && a.GetBoolean(),
                root.TryGetProperty("mode", out var m) ? m.GetString() ?? "" : "")
            {
                AdapterId = via?.Id,
                AdapterName = via?.Name,
            };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException
                                      or InvalidOperationException or FormatException or SocketException)
        {
            return null;
        }
    }

    private static async ValueTask<Stream> ConnectPinnedAsync(DnsEndPoint target, AdapterInfo via, CancellationToken ct)
    {
        var socket = await OpenPinnedAsync(target.Host, target.Port, via, ct).ConfigureAwait(false);
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>TCP socket bound and pinned (IP_UNICAST_IF) to <paramref name="via"/>.</summary>
    internal static async Task<Socket> OpenPinnedAsync(string host, int port, AdapterInfo via, CancellationToken ct)
    {
        var address = IPAddress.TryParse(host, out var literal)
            ? literal
            : (await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false))
              .First(a => a.AddressFamily == via.Address.AddressFamily);
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (address.AddressFamily == via.Address.AddressFamily)
            {
                DirectLink.PinToInterface(socket, via);
                socket.Bind(new IPEndPoint(via.Address, 0));
            }
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Looks for ProxyApp: the typed host, every adapter's gateway (USB tether and phone hotspot both make
    /// the phone the gateway), and the classic Android addresses if an adapter is on their network. With
    /// <paramref name="scanSubnets"/>, then tries every address of each small (/22 or smaller) network,
    /// which finds a phone on the same router Wi-Fi or a hotspot where the phone is not the gateway.
    /// Every probe is pinned to the adapter that owns the network.
    /// </summary>
    public static async Task<PhoneInfo?> FindAsync(string? typedHost, int httpPort = DefaultHttpPort,
        CancellationToken ct = default, bool scanSubnets = false, Action<string>? log = null,
        IReadOnlyList<AdapterInfo>? adapters = null, string? onlyAdapterId = null)
    {
        adapters ??= Adapters.List();
        var usable = string.IsNullOrEmpty(onlyAdapterId)
            ? adapters
            : adapters.Where(a => a.Id == onlyAdapterId).ToList();

        var candidates = new List<(string Host, AdapterInfo? Via, string Why)>();
        void Add(string host, string why)
        {
            if (candidates.Any(c => c.Host == host)) return;
            AdapterInfo? via = null;
            if (IPAddress.TryParse(host, out var ip))
            {
                if (adapters.Any(a => a.Address.Equals(ip))) return; // our own address
                via = Adapters.OnLink(usable, ip);
                // Not on any network of ours: only a typed host is worth trying (it may be routed).
                if (via == null && why != "typed") return;
            }
            candidates.Add((host, via, why));
        }

        if (!string.IsNullOrWhiteSpace(typedHost)) Add(typedHost.Trim(), "typed");
        foreach (var a in usable.OrderBy(a => Adapters.LooksLikePhone(a) ? 0 : 1))
            if (a.Gateway != null) Add(a.Gateway.ToString(), $"gateway of {a.Name}");
        Add("192.168.42.129", "Android USB tether");
        Add("192.168.43.1", "Android hotspot");

        log?.Invoke("Find phone: adapters " + (usable.Count == 0
            ? "none"
            : string.Join(", ", usable.Select(a => $"{a.Name} {a.Network}" + (a.Gateway != null ? $" gw {a.Gateway}" : "")))));
        log?.Invoke("Find phone: trying " + (candidates.Count == 0
            ? "nothing"
            : string.Join(", ", candidates.Select(c => $"{c.Host} ({c.Why}{(c.Via != null ? $", via {c.Via.Name}" : "")})"))));

        var found = await FirstAsync(candidates.Select(c => (Func<CancellationToken, Task<PhoneInfo?>>)(t =>
            ProbeAsync(c.Host, httpPort, t, c.Via))), ct).ConfigureAwait(false);
        if (found != null || !scanSubnets)
        {
            log?.Invoke(found != null ? $"Find phone: ProxyApp answered at {found.Host}" : "Find phone: no ProxyApp answered");
            return found;
        }

        var tried = candidates.Select(c => c.Host).ToHashSet();
        foreach (var adapter in usable)
        {
            var hosts = adapter.SubnetHosts().Where(h => !tried.Contains(h.ToString())).ToList();
            if (hosts.Count == 0)
            {
                if (adapter.PrefixLength is > 0 and < 22)
                    log?.Invoke($"Find phone: {adapter.Name} {adapter.Network} is too big to scan; type the phone's address");
                continue;
            }
            log?.Invoke($"Find phone: scanning {hosts.Count} addresses on {adapter.Name} {adapter.Network}...");
            found = await ScanAsync(hosts, httpPort, adapter, ct).ConfigureAwait(false);
            if (found != null)
            {
                log?.Invoke($"Find phone: ProxyApp answered at {found.Host} on {adapter.Name}");
                return found;
            }
        }
        log?.Invoke("Find phone: no ProxyApp answered. Is the server started in ProxyApp, and is this PC on its hotspot / USB tether?");
        return null;
    }

    /// <summary>Quick TCP check of the info port on many hosts, then a real info request on the ones that accept.</summary>
    private static async Task<PhoneInfo?> ScanAsync(IReadOnlyList<IPAddress> hosts, int httpPort, AdapterInfo via,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(ScanParallel);
        PhoneInfo? result = null;
        var tasks = hosts.Select(async host =>
        {
            try
            {
                await gate.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    timeout.CancelAfter(ScanConnectTimeout);
                    using var _ = await OpenPinnedAsync(host.ToString(), httpPort, via, timeout.Token).ConfigureAwait(false);
                }
                var info = await ProbeAsync(host.ToString(), httpPort, cts.Token, via).ConfigureAwait(false);
                if (info != null && Interlocked.CompareExchange(ref result, info, null) == null)
                    await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or IOException)
            {
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return result;
    }

    private static async Task<PhoneInfo?> FirstAsync(IEnumerable<Func<CancellationToken, Task<PhoneInfo?>>> probes,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = probes.Select(p => p(cts.Token)).ToList();
        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(done);
            var info = await done.ConfigureAwait(false);
            if (info != null)
            {
                await cts.CancelAsync().ConfigureAwait(false);
                return info;
            }
        }
        return null;
    }
}
