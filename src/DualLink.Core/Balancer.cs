using System.Net;
using System.Net.Sockets;

namespace DualLink.Core;

public enum BalanceMode
{
    Balance,
    DirectOnly,
    PhoneOnly,
}

/// <summary>
/// Weighted least-connections: each new connection goes to the link with the lowest
/// (active + 1) / weight. A slower link keeps its connections longer, so it naturally gets
/// fewer new ones - which suits chunked downloaders like hf_xet.
/// </summary>
public sealed class Balancer(IReadOnlyList<Link> links)
{
    private readonly Lock gate = new();
    private long sequence;
    private volatile Link[] links = links.ToArray();

    public IReadOnlyList<Link> Links => links;

    /// <summary>Replaces the link set (adapters added/removed in Settings). Open connections keep their lease.</summary>
    public void SetLinks(IEnumerable<Link> next)
    {
        lock (gate) links = next.ToArray();
    }
    public BalanceMode Mode { get; set; } = BalanceMode.Balance;

    internal async Task<(Socket Socket, Link.Lease Lease)> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var tried = new HashSet<Link>();
        var localOnly = IsPrivate(host);
        LinkConnectException? last = null;
        while (true)
        {
            Link.Lease? lease;
            lock (gate)
            {
                var link = Pick(tried, localOnly);
                if (link != null) link.LastPicked = ++sequence;
                lease = link?.Acquire();
            }
            if (lease == null)
                throw last ?? new LinkConnectException("No link available", linkFault: true);

            tried.Add(lease.Link);
            try
            {
                var socket = await lease.Link.ConnectAsync(host, port, ct).ConfigureAwait(false);
                lease.Link.ReportSuccess();
                return (socket, lease);
            }
            catch (LinkConnectException e)
            {
                lease.Dispose();
                // A LAN host that does not answer (a scan, a powered-off NAS, an off-subnet phone address)
                // says nothing about the internet link, so only hard failures count for private targets.
                if (e.Counts && (!localOnly || e.LinkFault)) lease.Link.ReportFailure(e.Message, e.LinkFault);
                last = e;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
    }

    internal static bool IsPrivate(string host) => IPAddress.TryParse(host, out var ip) && IsPrivate(ip);

    internal static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
        var b = ip.GetAddressBytes();
        return b[0] == 10
               || (b[0] == 172 && b[1] is >= 16 and <= 31)
               || (b[0] == 192 && b[1] == 168)
               || (b[0] == 169 && b[1] == 254);
    }

    private Link? Pick(HashSet<Link> tried, bool localOnly)
    {
        var allowed = links.Where(l => localOnly ? l is DirectLink : Mode switch
        {
            BalanceMode.DirectOnly => l is DirectLink,
            BalanceMode.PhoneOnly => l is PhoneLink,
            _ => true,
        }).Where(l => !tried.Contains(l) && l.Enabled && l.Configured && l.Weight > 0).ToList();

        // Prefer healthy links; fall back to links in backoff rather than failing outright.
        var pool = allowed.Where(l => !l.IsDown).ToList();
        if (pool.Count == 0) pool = allowed;
        return pool
            .OrderBy(l => (l.Active + 1) / l.Weight)
            .ThenByDescending(l => l.Weight)
            .ThenBy(l => l.LastPicked)
            .FirstOrDefault();
    }
}
