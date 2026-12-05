using System.Diagnostics;

namespace DualLink.Core;

public sealed record LinkSnapshot(string Name, bool Available, bool Enabled, string Status, string? LastError,
    int Active, long TotalConnections, double DownRate, double UpRate, long BytesDown, long BytesUp, double Weight);

public sealed record EngineSnapshot(bool Running, int Port, BalanceMode Mode, IReadOnlyList<LinkSnapshot> Links,
    string? Error)
{
    public double DownRate => Links.Sum(l => l.DownRate);
    public double UpRate => Links.Sum(l => l.UpRate);
    public int AvailableLinks => Links.Count(l => l.Available);
}

/// <summary>Owns the links, balancer, local proxy and the health/stats timers.</summary>
public sealed class Engine : IAsyncDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private const int HealthEveryTicks = 3;
    private const int AdapterRefreshTicks = 5;
    private const int FindAfterFailedProbes = 2;

    public const string AutoLanName = "Direct (LAN)";
    public const string PhoneName = "Phone (mobile data)";

    private List<LanSlot> lans = [];
    /// <summary>Automatic LAN link used only while none of the picked adapters is connected.</summary>
    private LanSlot? fallback;
    private string lanKey = "\0";
    private readonly PhoneLink phone;
    private readonly Balancer balancer;
    private readonly Lock gate = new();
    private Settings settings;
    private volatile AdapterInfo? directAdapter;
    private LocalProxy? proxy;
    private CancellationTokenSource? loopStop;
    private Task? loop;
    private string? error;
    private int failedPhoneProbes;
    private bool finding;
    private DateTime lastScan = DateTime.MinValue;
    private string lastFindReport = "";
    private static readonly TimeSpan ScanEvery = TimeSpan.FromMinutes(2);

    public Engine(Settings settings)
    {
        this.settings = settings.Clone();
        phone = new PhoneLink(PhoneName);
        balancer = new Balancer([phone]);
        ApplyLinks();
    }

    public event Action<EngineSnapshot>? Updated;
    public event Action<string>? Log;

    /// <summary>Raised when auto-discovery finds the phone at a new address; the UI should persist it.</summary>
    public event Action<PhoneInfo>? PhoneFound;

    public Settings Settings
    {
        get { lock (gate) return settings.Clone(); }
    }

    public bool Running => proxy != null;

    public void Start()
    {
        if (proxy != null) return;
        RefreshAdapters();
        try
        {
            var p = new LocalProxy(balancer, settings.ListenPort);
            p.Log += m => Log?.Invoke(m);
            p.Start();
            proxy = p;
            error = null;
        }
        catch (Exception e)
        {
            error = $"Cannot listen on 127.0.0.1:{settings.ListenPort}: {e.Message}";
            Log?.Invoke(error);
            throw;
        }
        loopStop = new CancellationTokenSource();
        loop = Task.Run(() => LoopAsync(loopStop.Token));
        Log?.Invoke($"Listening on 127.0.0.1:{settings.ListenPort}");
    }

    public async Task StopAsync()
    {
        if (loopStop != null)
        {
            await loopStop.CancelAsync().ConfigureAwait(false);
            try
            {
                if (loop != null) await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            loopStop.Dispose();
            loopStop = null;
            loop = null;
        }
        if (proxy != null)
        {
            await proxy.DisposeAsync().ConfigureAwait(false);
            proxy = null;
        }
        Updated?.Invoke(Snapshot());
    }

    /// <summary>Applies new settings; restarts the listener only if the port changed.</summary>
    public async Task ApplyAsync(Settings next)
    {
        bool restart;
        lock (gate)
        {
            restart = Running && next.ListenPort != settings.ListenPort;
            settings = next.Clone();
            ApplyLinks();
        }
        failedPhoneProbes = 0;
        RefreshAdapters();
        if (Running && !restart) Rebalance();
        if (restart)
        {
            await StopAsync().ConfigureAwait(false);
            Start();
        }
        _ = Task.Run(() => HealthAsync(CancellationToken.None));
    }

    public void SetMode(BalanceMode mode)
    {
        lock (gate)
        {
            settings.Mode = mode;
            balancer.Mode = mode;
        }
        Rebalance();
        Updated?.Invoke(Snapshot());
    }

    /// <summary>
    /// Moves open connections onto the current links/weights/mode by closing the excess on overloaded
    /// links; apps reconnect and are placed by the balancer.
    /// </summary>
    public int Rebalance()
    {
        var p = proxy;
        if (p == null) return 0;
        var mode = balancer.Mode;
        var closed = p.Rebalance(l => l.Available && mode switch
        {
            BalanceMode.DirectOnly => l is DirectLink,
            BalanceMode.PhoneOnly => l is PhoneLink,
            _ => true,
        });
        Log?.Invoke(closed > 0
            ? $"Rebalance: closed {closed} connection(s) on overloaded links; apps reconnect and are spread by the weights"
            : "Rebalance: connections already match the weights");
        return closed;
    }

    /// <summary>Plain-text report for troubleshooting (adapters, choice, link states).</summary>
    public string Diagnostics()
    {
        Settings s;
        lock (gate) s = settings.Clone();
        var adapters = Adapters.List();
        List<string> lines =
        [
            $"DualLink {typeof(Engine).Assembly.GetName().Version}  {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            $"OS: {Environment.OSVersion}",
            $"Proxy: 127.0.0.1:{s.ListenPort} running={Running} mode={balancer.Mode}",
            $"Virtual NIC: setting={(s.VirtualNic ? "on" : "off")} adapter up={VirtualNic.IsUp()}",
            $"Phone: {s.PhoneHost}:{s.PhoneSocksPort} key={(string.IsNullOrEmpty(s.PhoneKey) ? "no" : "yes")}",
            $"Phone adapter setting: {(string.IsNullOrEmpty(s.PhoneAdapterId) ? "automatic" : s.PhoneAdapterId)}",
            $"Phone adapter in use: {phone.Via?.ToString() ?? "none (Windows routing)"} (if {phone.Via?.Index})",
            $"Phone route note: {Adapters.PhoneRouteNote(adapters, s.PhoneHost, s.PhoneAdapterId) ?? "-"}",
            $"LAN adapters setting: {(s.LanAdapters.Count == 0 ? "automatic" : string.Join(", ", s.LanAdapters.Select(a => $"{a.Name} w={a.Weight} ({a.Id})")))}",
            .. lans.Select(l => $"{l.Link.Name} uses: {l.Adapter?.ToString() ?? "NONE (not connected)"} (if {l.Adapter?.Index})"),
            "Adapters:",
            Adapters.Describe(adapters),
            "Links:",
        ];
        lines.AddRange(balancer.Links.Select(l =>
            $"{l.Name}: available={l.Available} status='{l.Status}' error='{l.LastError}' active={l.Active} total={l.TotalConnections} down={l.BytesDown}"));
        return string.Join(Environment.NewLine, lines);
    }

    public Task<SpeedReport> SpeedTestAsync(IProgress<string>? progress, CancellationToken ct = default) =>
        SpeedTest.RunAsync(balancer.Links, progress: progress, ct: ct);

    public Task<IReadOnlyList<LinkTestResult>> TestLinksAsync(CancellationToken ct = default) =>
        LinkTester.RunAsync(balancer.Links, ct);

    public IReadOnlyList<AdapterInfo> ListAdapters() => Adapters.List();

    /// <summary>Adapter automatic mode would pick (shown in Settings).</summary>
    public AdapterInfo? DirectAdapter => directAdapter;

    /// <summary>Copies speed-test weights (keyed by link name) into settings.</summary>
    public Settings WithWeights(Settings s, IReadOnlyDictionary<string, double> weights)
    {
        var next = s.Clone();
        foreach (var (name, weight) in weights)
        {
            if (name == PhoneName) next.PhoneWeight = weight;
            else if (name == AutoLanName) next.DirectWeight = weight;
            else
            {
                var id = lans.FirstOrDefault(l => l.Link.Name == name)?.Id;
                var choice = next.LanAdapters.FirstOrDefault(a => a.Id == id);
                if (choice != null) choice.Weight = weight;
            }
        }
        return next;
    }

    public static string LanLinkName(string adapterName) => $"Direct: {adapterName}";

    public EngineSnapshot Snapshot() => new(
        Running,
        settings.ListenPort,
        balancer.Mode,
        balancer.Links.Where(l => l != fallback?.Link || fallback.Adapter != null).Select(l => new LinkSnapshot(l.Name, l.Available, l.Enabled, l.Status, l.LastError,
            l.Active, l.TotalConnections, l.DownRate, l.UpRate, l.BytesDown, l.BytesUp, l.Weight)).ToList(),
        error);

    private void ApplyLinks()
    {
        balancer.Mode = settings.Mode;
        var key = string.Join("|", settings.LanAdapters.Select(a => a.Id));
        if (key != lanKey)
        {
            // Adapter set changed: new links (existing connections keep running on the old ones).
            lanKey = key;
            var adapters = Adapters.List();
            if (settings.LanAdapters.Count == 0)
            {
                lans = [fallback ?? lans.FirstOrDefault(l => l.Id == null) ?? new LanSlot(null, AutoLanName)];
                fallback = null;
            }
            else
            {
                // Keep the link objects of adapters that stay ticked: their open connections and stats carry on.
                var keep = lans.Where(l => l.Id != null).DistinctBy(l => l.Id).ToDictionary(l => l.Id!);
                lans = settings.LanAdapters.Select(c => keep.TryGetValue(c.Id, out var existing)
                    ? existing
                    : new LanSlot(c.Id, LanLinkName(
                        adapters.FirstOrDefault(a => a.Id == c.Id)?.Name is { Length: > 0 } n ? n
                        : c.Name.Length > 0 ? c.Name : "adapter"))).ToList();
                fallback = fallback ?? new LanSlot(null, AutoLanName);
                lans.Add(fallback);
            }
            balancer.SetLinks([.. lans.Select(l => l.Link), phone]);
        }
        foreach (var l in lans)
            l.Link.Weight = Math.Max(0, l == fallback
                ? settings.LanAdapters.Max(a => a.Weight)
                : l.Id == null
                    ? settings.DirectWeight
                    : settings.LanAdapters.FirstOrDefault(a => a.Id == l.Id)?.Weight ?? 1);
        phone.Weight = Math.Max(0, settings.PhoneWeight);
        phone.Endpoint = string.IsNullOrWhiteSpace(settings.PhoneHost)
            ? null
            : new PhoneEndpoint(settings.PhoneHost.Trim(), settings.PhoneSocksPort,
                string.IsNullOrWhiteSpace(settings.PhoneKey) ? null : settings.PhoneKey.Trim());
    }

    private void RefreshAdapters()
    {
        Settings s;
        lock (gate) s = settings;
        var adapters = Adapters.List();
        directAdapter = Adapters.PickDirect(adapters, null, s.PhoneHost, s.PhoneAdapterId);
        var anyPicked = lans.Any(l => l.Id != null && adapters.Any(a => a.Id == l.Id));
        foreach (var lan in lans)
        {
            if (lan == fallback)
            {
                // None of the ticked adapters is connected: keep the internet working on the automatic pick.
                var use = anyPicked ? null : directAdapter;
                var was = lan.Adapter;
                lan.Adapter = use;
                if (was?.Address.Equals(use?.Address) != true && (use != null || was != null))
                    Log?.Invoke(use != null
                        ? $"None of the adapters ticked in Settings is connected; falling back to {use} (interface {use.Index})"
                        : "A ticked adapter is connected again; automatic fallback off");
                continue;
            }
            var picked = lan.Id == null ? directAdapter : adapters.FirstOrDefault(a => a.Id == lan.Id);
            var old = lan.Adapter;
            lan.Adapter = picked;
            if (old?.Address.Equals(picked?.Address) != true || lan.Logged == false)
            {
                lan.Logged = true;
                Log?.Invoke(picked != null
                    ? $"{lan.Link.Name} uses {picked} (interface {picked.Index})" +
                      (System.Net.IPAddress.TryParse(s.PhoneHost?.Trim(), out var ph) && (picked.Contains(ph) || picked.Gateway?.Equals(ph) == true)
                          ? " - WARNING: this is the phone's own network, the same mobile data as the Phone link; untick it in Settings" : "") +
                      (picked.Gateway == null && picked.Type != System.Net.NetworkInformation.NetworkInterfaceType.Ppp
                          ? " - WARNING: no default gateway, internet will not work through it" : "")
                    : lan.Id == null
                        ? "No LAN adapter found for the Direct link. Pick one in Settings > LAN."
                        : $"{lan.Link.Name}: adapter not connected");
            }
        }

        var oldVia = phone.Via;
        var via = Adapters.PickPhone(adapters, s.PhoneAdapterId, s.PhoneHost);
        phone.Via = via;
        var note = Adapters.PhoneRouteNote(adapters, s.PhoneHost, s.PhoneAdapterId);
        if (note != phone.RouteNote && note != null) Log?.Invoke($"Phone: {note}");
        phone.RouteNote = note;
        // A private phone address with no adapter on its network cannot work, and with the virtual NIC on
        // trying anyway loops the connection back into DualLink. Fail fast until the network shows up.
        phone.Unroutable = via == null && System.Net.IPAddress.TryParse(s.PhoneHost?.Trim(), out var phoneIp)
                                       && Balancer.IsPrivate(phoneIp);
        if (oldVia?.Id != via?.Id || oldVia?.Address.Equals(via?.Address) == false)
            Log?.Invoke(via != null
                ? $"Phone link goes through {via} (interface {via.Index})"
                : string.IsNullOrWhiteSpace(s.PhoneHost) ? "Phone not set" : $"Phone {s.PhoneHost}: no adapter on its network, using Windows routing");
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var last = watch.Elapsed;
        var tick = 0;
        using var timer = new PeriodicTimer(Tick);
        await HealthAsync(ct).ConfigureAwait(false);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            tick++;
            var now = watch.Elapsed;
            var seconds = (now - last).TotalSeconds;
            last = now;
            foreach (var l in balancer.Links) l.Sample(seconds);
            if (tick % AdapterRefreshTicks == 0) RefreshAdapters();
            if (tick % HealthEveryTicks == 0) await HealthAsync(ct).ConfigureAwait(false);
            Updated?.Invoke(Snapshot());
        }
    }

    private async Task HealthAsync(CancellationToken ct)
    {
        foreach (var link in balancer.Links)
        {
            bool ok;
            try
            {
                ok = await link.ProbeAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                ok = false;
            }
            if (ok) link.ReportProbeOk();
            if (link == phone)
            {
                failedPhoneProbes = ok ? 0 : failedPhoneProbes + 1;
                if (!ok && failedPhoneProbes >= FindAfterFailedProbes) _ = FindPhoneInBackground();
            }
        }
    }

    private async Task FindPhoneInBackground()
    {
        Settings s;
        lock (gate)
        {
            if (finding || !settings.AutoFindPhone) return;
            finding = true;
            s = settings.Clone();
        }
        try
        {
            // Background search: gateways every time, a full subnet scan at most every 2 minutes.
            var scan = DateTime.UtcNow - lastScan > ScanEvery;
            if (scan) lastScan = DateTime.UtcNow;
            var report = new List<string>();
            var info = await PhoneDiscovery.FindAsync(null, s.PhoneHttpPort, scanSubnets: scan, log: report.Add,
                onlyAdapterId: s.PhoneAdapterId).ConfigureAwait(false);
            // Only log the search when it differs from the last one (it repeats every few seconds).
            var text = string.Join("\n", report.Where(l => !l.Contains("scanning", StringComparison.Ordinal)));
            if (text != lastFindReport)
            {
                lastFindReport = text;
                foreach (var line in report) Log?.Invoke(line);
            }
            if (info == null) return;
            if (info.Host == s.PhoneHost && info.SocksPort == s.PhoneSocksPort) return;
            Log?.Invoke($"Found phone at {info.Host} (SOCKS {info.SocksPort})");
            lock (gate)
            {
                settings.PhoneHost = info.Host;
                settings.PhoneSocksPort = info.SocksPort;
                settings.PhoneHttpPort = info.HttpPort;
                ApplyLinks();
            }
            failedPhoneProbes = 0;
            RefreshAdapters(); // the phone's address decides which adapter is excluded from Direct
            PhoneFound?.Invoke(info);
        }
        finally
        {
            lock (gate) finding = false;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>One Direct link and the adapter it currently resolves to (Id null = automatic pick).</summary>
    private sealed class LanSlot
    {
        private volatile AdapterInfo? adapter;

        public LanSlot(string? id, string name)
        {
            Id = id;
            Link = new DirectLink(name, () => adapter);
        }

        public string? Id { get; }
        public DirectLink Link { get; }
        public bool Logged { get; set; }

        public AdapterInfo? Adapter
        {
            get => adapter;
            set => adapter = value;
        }
    }
}
