using System.Diagnostics;
using System.Net.Http.Headers;

namespace DualLink.Core;

public sealed record SpeedPhase(string Name, IReadOnlyDictionary<string, double> BytesPerSecond, string? Error)
{
    public double Total => BytesPerSecond.Values.Sum();
}

public sealed record SpeedReport(IReadOnlyList<SpeedPhase> Phases, IReadOnlyDictionary<string, double> SuggestedWeights);

/// <summary>
/// Downloads ranges of a real file through each link directly (bypassing the balancer):
/// every link alone, then all links together. Uses a real HTTPS file behind a CDN (redirects followed).
/// </summary>
public static class SpeedTest
{
    /// <summary>~340 MB public file on a CDN that supports range requests.</summary>
    public const string DefaultUrl =
        "https://huggingface.co/Qwen/Qwen2.5-0.5B-Instruct-GGUF/resolve/main/qwen2.5-0.5b-instruct-q2_k.gguf";

    private const long ChunkBytes = 8L * 1024 * 1024;
    private const long SpanBytes = 320L * 1024 * 1024;

    public static async Task<SpeedReport> RunAsync(IReadOnlyList<Link> links, string? url = null,
        TimeSpan? phaseLength = null, int connectionsPerLink = 6, IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var target = new Uri(url ?? DefaultUrl);
        var length = phaseLength ?? TimeSpan.FromSeconds(10);
        var usable = links.Where(l => l.Enabled && l.Configured).ToList();
        var phases = new List<SpeedPhase>();

        foreach (var link in usable)
        {
            progress?.Report($"Measuring {link.Name} alone ({length.TotalSeconds:0} s)...");
            var phase = await MeasureAsync($"{link.Name} alone", [link], target, length, connectionsPerLink, ct)
                .ConfigureAwait(false);
            progress?.Report(Describe(phase));
            phases.Add(phase);
        }
        if (usable.Count > 1)
        {
            progress?.Report($"Measuring all links together ({length.TotalSeconds:0} s)...");
            var phase = await MeasureAsync("Together", usable, target, length, connectionsPerLink, ct).ConfigureAwait(false);
            progress?.Report(Describe(phase));
            phases.Add(phase);
        }
        return new SpeedReport(phases, Suggest(phases, usable));
    }

    public static string Describe(SpeedPhase p)
    {
        var parts = p.BytesPerSecond.Select(kv => $"{kv.Key} {Mb(kv.Value)}");
        var text = $"{p.Name}: {string.Join(", ", parts)}";
        if (p.BytesPerSecond.Count > 1) text += $"  = total {Mb(p.Total)}";
        if (p.Error != null) text += $"  [{p.Error}]";
        return text;
    }

    private static string Mb(double bytesPerSecond) =>
        $"{bytesPerSecond / 1048576:0.00} MB/s ({bytesPerSecond * 8 / 1_000_000:0} Mbit/s)";

    /// <summary>Weights proportional to each link's solo speed, slowest = 1, in 0.5 steps.</summary>
    internal static Dictionary<string, double> Suggest(IReadOnlyList<SpeedPhase> phases, IReadOnlyList<Link> links)
    {
        var solo = links
            .Select(l => (l.Name, Speed: phases.FirstOrDefault(p => p.Name == $"{l.Name} alone")?.BytesPerSecond
                .GetValueOrDefault(l.Name) ?? 0))
            .ToList();
        var slowest = solo.Where(s => s.Speed > 0).Select(s => s.Speed).DefaultIfEmpty(0).Min();
        return solo.ToDictionary(s => s.Name, s =>
            slowest <= 0 || s.Speed <= 0 ? 0 : Math.Clamp(Math.Round(s.Speed / slowest * 2) / 2, 1, 10));
    }

    private static async Task<SpeedPhase> MeasureAsync(string name, IReadOnlyList<Link> links, Uri url,
        TimeSpan length, int connectionsPerLink, CancellationToken ct)
    {
        var counters = new long[links.Count];
        string? error = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clients = links.Select(l => Client(l, connectionsPerLink)).ToList();
        var watch = Stopwatch.StartNew();
        stop.CancelAfter(length);
        try
        {
            var workers = new List<Task>();
            for (var i = 0; i < links.Count; i++)
            {
                for (var w = 0; w < connectionsPerLink; w++)
                {
                    var linkIndex = i;
                    var worker = i * connectionsPerLink + w;
                    workers.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await WorkerAsync(clients[linkIndex], url, worker, links.Count * connectionsPerLink,
                                n => Interlocked.Add(ref counters[linkIndex], n), stop.Token).ConfigureAwait(false);
                        }
                        catch (Exception) when (stop.IsCancellationRequested)
                        {
                            // End of the measuring window.
                        }
                        catch (Exception e)
                        {
                            error ??= $"{links[linkIndex].Name}: {Inner(e).Message}";
                        }
                    }, CancellationToken.None));
                }
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
        }
        var seconds = Math.Max(watch.Elapsed.TotalSeconds, 0.001);
        ct.ThrowIfCancellationRequested();
        var result = new Dictionary<string, double>();
        for (var i = 0; i < links.Count; i++) result[links[i].Name] = Interlocked.Read(ref counters[i]) / seconds;
        return new SpeedPhase(name, result, error);
    }

    private static async Task WorkerAsync(HttpClient client, Uri url, int worker, int workers, Action<int> count,
        CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        for (long round = 0; !ct.IsCancellationRequested; round++)
        {
            var start = (worker + round * workers) * ChunkBytes % SpanBytes;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(start, start + ChunkBytes - 1);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode} from {response.RequestMessage?.RequestUri?.Host}");
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            int n;
            while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0) count(n);
        }
    }

    /// <summary>HttpClient whose every TCP connection is opened by the given link.</summary>
    internal static HttpClient Client(Link link, int connections)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            MaxConnectionsPerServer = connections,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            ConnectCallback = async (context, token) =>
            {
                var socket = await link.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, token)
                    .ConfigureAwait(false);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            },
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DualLink-speedtest/1.0");
        return client;
    }

    private static Exception Inner(Exception e)
    {
        while (e.InnerException != null) e = e.InnerException;
        return e;
    }
}
