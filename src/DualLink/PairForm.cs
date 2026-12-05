using DualLink.Core;

namespace DualLink;

/// <summary>
/// Manual pairing without the QR code: type what ProxyApp shows under "Proxy address" (SOCKS5 address and
/// Password), test it step by step, then use it.
/// </summary>
internal sealed class PairForm : Form
{
    private readonly TextBox host = new() { Width = 200 };
    private readonly NumericUpDown socksPort = new() { Minimum = 1, Maximum = 65535, Width = 90 };
    private readonly NumericUpDown httpPort = new() { Minimum = 1, Maximum = 65535, Width = 90 };
    private readonly TextBox key = new() { Width = 200 };
    private readonly ComboBox adapter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420 };
    private readonly TextBox pairLink = new() { Width = 420, PlaceholderText = "optional: proxyapp://pair?h=...&p=...&s=...&k=..." };
    private readonly TextBox output = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        Width = 560,
        Height = 190,
        Font = new Font(FontFamily.GenericMonospace, 8.5f),
    };
    private readonly Button test = new() { Text = "Test", AutoSize = true };
    private readonly Button scan = new() { Text = "Scan networks", AutoSize = true };
    private readonly Button use = new() { Text = "Use this phone", AutoSize = true };
    private readonly IReadOnlyList<AdapterInfo> adapters;
    private CancellationTokenSource? running;

    /// <summary>host, SOCKS port, HTTP port, key, phone adapter id ("" = automatic).</summary>
    public event Action<string, int, int, string, string>? Paired;

    public PairForm(Settings s, IReadOnlyList<AdapterInfo> adapters)
    {
        this.adapters = adapters;
        Text = "Pair with ProxyApp manually";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9f);
        Padding = new Padding(12);

        host.Text = s.PhoneHost;
        socksPort.Value = Math.Clamp(s.PhoneSocksPort, 1, 65535);
        httpPort.Value = Math.Clamp(s.PhoneHttpPort, 1, 65535);
        key.Text = s.PhoneKey;
        AdapterChoice.Fill(adapter, adapters, s.PhoneAdapterId, "Automatic (the adapter on the phone's network)");

        var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        var intro = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(580, 0),
            Text = "On the phone: ProxyApp > Share internet > start the server. Under \"Proxy address\" it lists " +
                   "SOCKS5 (interface) address:port, and Username/Password if \"Only paired devices\" is on. " +
                   "Type the SOCKS5 address for the connection this PC uses (hotspot Wi-Fi or USB tethering) " +
                   "and the Password, then press Test.",
        };
        grid.Controls.Add(intro, 0, 0);
        grid.SetColumnSpan(intro, 2);
        grid.RowCount = 1;
        Row(grid, "Phone address", host);
        Row(grid, "SOCKS5 port", socksPort);
        Row(grid, "Info/HTTP port", httpPort);
        Row(grid, "Password (key)", key);
        Row(grid, "PC adapter to phone", adapter);
        Row(grid, "Pair link (text)", pairLink);
        Row(grid, "", output);

        pairLink.TextChanged += (_, _) =>
        {
            var pair = PairLink.Parse(pairLink.Text);
            if (pair == null) return;
            host.Text = pair.Host;
            socksPort.Value = pair.SocksPort;
            httpPort.Value = pair.HttpPort;
            key.Text = pair.Key ?? "";
            Say($"Pair link read: {pair.Host} SOCKS {pair.SocksPort}{(pair.Key != null ? ", with key" : "")}");
        };
        test.Click += async (_, _) => await TestAsync();
        scan.Click += async (_, _) => await ScanAsync();
        use.Click += (_, _) => Use();
        var close = new Button { Text = "Close", AutoSize = true };
        close.Click += (_, _) => Close();
        CancelButton = close;
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([close, use, test, scan]);
        grid.Controls.Add(buttons, 0, grid.RowCount);
        grid.SetColumnSpan(buttons, 2);
        Controls.Add(grid);

        Say("This PC's networks:");
        foreach (var a in adapters)
            Say($"  {a.Name}: {a.Address} ({a.Network}){(a.Gateway != null ? $" gateway {a.Gateway}" : "")}  [{a.Description}]");
        FormClosed += (_, _) => running?.Cancel();
    }

    private string AdapterId => (adapter.SelectedItem as AdapterChoice)?.Id ?? "";

    private async Task TestAsync()
    {
        if (!Begin()) return;
        try
        {
            Say($"Testing {host.Text.Trim()}:{socksPort.Value}...");
            var r = await PhoneTester.RunAsync(host.Text, (int)socksPort.Value, (int)httpPort.Value, key.Text,
                AdapterId, adapters, running!.Token);
            foreach (var step in r.Steps) Say("  " + step);
            Say(r.Ok ? "OK - press \"Use this phone\"." : "Not working yet - see the steps above.");
            if (r.Info != null && r.Info.SocksPort != socksPort.Value) socksPort.Value = r.Info.SocksPort;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            End();
        }
    }

    private async Task ScanAsync()
    {
        if (!Begin()) return;
        try
        {
            var progress = new Progress<string>(Say);
            var info = await Task.Run(() => PhoneDiscovery.FindAsync(host.Text, (int)httpPort.Value, running!.Token,
                scanSubnets: true, log: m => ((IProgress<string>)progress).Report("  " + m), adapters: adapters,
                onlyAdapterId: AdapterId));
            if (info == null) return;
            host.Text = info.Host;
            socksPort.Value = info.SocksPort;
            httpPort.Value = info.HttpPort;
            Say($"Found ProxyApp at {info.Host} (SOCKS {info.SocksPort}{(info.AdapterName != null ? $", on {info.AdapterName}" : "")})." +
                (info.Auth ? " It needs the Password from the phone's screen." : "") + " Press Test.");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            End();
        }
    }

    private void Use()
    {
        if (host.Text.Trim().Length == 0)
        {
            Say("Type the phone's address first.");
            return;
        }
        Paired?.Invoke(host.Text.Trim(), (int)socksPort.Value, (int)httpPort.Value, key.Text.Trim(), AdapterId);
        Close();
    }

    private bool Begin()
    {
        if (running != null) return false;
        running = new CancellationTokenSource();
        test.Enabled = scan.Enabled = false;
        return true;
    }

    private void End()
    {
        running?.Dispose();
        running = null;
        if (!IsDisposed) test.Enabled = scan.Enabled = true;
    }

    private void Say(string line)
    {
        if (IsDisposed) return;
        output.AppendText(line + Environment.NewLine);
    }

    private static void Row(TableLayoutPanel grid, string label, Control control)
    {
        grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 8, 0) },
            0, grid.RowCount);
        grid.Controls.Add(control, 1, grid.RowCount);
        grid.RowCount++;
    }
}

internal sealed record AdapterChoice(string? Id, string Label)
{
    public override string ToString() => Label;

    public static void Fill(ComboBox box, IReadOnlyList<AdapterInfo> adapters, string? selectedId, string automatic)
    {
        box.Items.Clear();
        box.Items.Add(new AdapterChoice(null, automatic));
        foreach (var a in adapters) box.Items.Add(new AdapterChoice(a.Id, Describe(a)));
        if (!string.IsNullOrEmpty(selectedId) && adapters.All(a => a.Id != selectedId))
            box.Items.Add(new AdapterChoice(selectedId, "(saved adapter, not connected now)"));
        box.SelectedIndex = Math.Max(0, box.Items.Cast<AdapterChoice>().ToList()
            .FindIndex(c => c.Id != null && c.Id == selectedId));
    }

    public static string Describe(AdapterInfo a) =>
        $"{a.Name} - {a.Address}/{a.PrefixLength}" + (a.Gateway != null ? $" gw {a.Gateway}" : " (no gateway)") +
        $"  [{a.Description}]";
}
