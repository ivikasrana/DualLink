using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace DualLink.Core;

public sealed record LinkTestResult(string Link, string? PublicIp, string? Error, TimeSpan Elapsed);

/// <summary>Asks a "what is my IP" service through each link, bypassing the balancer.</summary>
public static class LinkTester
{
    public const string Host = "api.ipify.org";

    public static async Task<IReadOnlyList<LinkTestResult>> RunAsync(IEnumerable<Link> links, CancellationToken ct = default)
    {
        var tasks = links.Select(l => TestAsync(l, ct));
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public static async Task<LinkTestResult> TestAsync(Link link, CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        if (!link.Configured) return new LinkTestResult(link.Name, null, "not configured", watch.Elapsed);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var socket = await link.ConnectAsync(Host, 80, timeout.Token).ConfigureAwait(false);
            await using var stream = new NetworkStream(socket);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET / HTTP/1.1\r\nHost: {Host}\r\nUser-Agent: DualLink\r\nConnection: close\r\n\r\n"), timeout.Token)
                .ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.ASCII);
            var response = await reader.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            var split = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (!response.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) || split < 0)
                return new LinkTestResult(link.Name, null, "unexpected reply", watch.Elapsed);
            return new LinkTestResult(link.Name, response[(split + 4)..].Trim(), null, watch.Elapsed);
        }
        catch (Exception e) when (e is LinkConnectException or SocketException or IOException or OperationCanceledException)
        {
            return new LinkTestResult(link.Name, null, e is OperationCanceledException ? "timed out" : e.Message, watch.Elapsed);
        }
    }
}
