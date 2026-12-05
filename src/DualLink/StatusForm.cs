using DualLink.Core;

namespace DualLink;

internal sealed class StatusForm : Form
{
    private readonly ListView links = new()
    {
        View = View.Details,
        FullRowSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
        Dock = DockStyle.Top,
        Height = 110,
    };

    private readonly Label summary = new() { Dock = DockStyle.Top, Height = 46, Padding = new Padding(4, 8, 4, 0) };
    private readonly TextBox log = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill,
        Font = new Font(FontFamily.GenericMonospace, 8.5f),
    };

    private readonly Button speed;

    public StatusForm(Func<int> port, Func<Task<IReadOnlyList<LinkTestResult>>> testLinks, Func<string> diagnostics,
        Func<IProgress<string>, Task<SpeedReport>> speedTest, Action<IReadOnlyDictionary<string, double>> applyWeights,
        Func<int> rebalance)
    {
        Text = "DualLink";
        Width = 760;
        Height = 420;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9f);

        foreach (var (name, width) in new[]
                 {
                     ("Link", 150), ("State", 210), ("Conns", 60), ("Download", 95), ("Upload", 85),
                     ("Total down", 90), ("Weight", 55),
                 })
            links.Columns.Add(name, width);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft };
        var close = new Button { Text = "Close", AutoSize = true };
        close.Click += (_, _) => Close();
        var terminal = new Button { Text = "Open terminal with proxy", AutoSize = true };
        terminal.Click += (_, _) => ProxyTerminal.OpenPowerShell(port());
        var copy = new Button { Text = "Copy proxy address", AutoSize = true };
        copy.Click += (_, _) => Clipboard.SetText($"127.0.0.1:{port()}");
        var test = new Button { Text = "Test links", AutoSize = true };
        test.Click += async (_, _) =>
        {
            test.Enabled = false;
            AddLog($"Testing: asking {LinkTester.Host} for the public IP through each link...");
            try
            {
                var results = await testLinks();
                foreach (var r in results)
                    AddLog(r.PublicIp != null
                        ? $"  {r.Link}: public IP {r.PublicIp} ({r.Elapsed.TotalMilliseconds:0} ms)"
                        : $"  {r.Link}: FAILED - {r.Error}");
                var ips = results.Where(r => r.PublicIp != null).Select(r => r.PublicIp).ToList();
                if (ips.Count >= 2)
                    AddLog(ips.Distinct().Count() < ips.Count
                        ? "  Some links leave from the SAME public IP - they share one internet connection, so merging them adds nothing."
                        : "  OK: every link leaves from a different IP.");
            }
            finally
            {
                if (!IsDisposed) test.Enabled = true;
            }
        };
        var diag = new Button { Text = "Copy diagnostics", AutoSize = true };
        diag.Click += (_, _) =>
        {
            Clipboard.SetText(diagnostics() + Environment.NewLine + "Log:" + Environment.NewLine + log.Text);
            AddLog("Diagnostics copied to the clipboard.");
        };
        speed = new Button { Text = "Speed test", AutoSize = true };
        speed.Click += async (_, _) =>
        {
            speed.Enabled = false;
            AddLog("Speed test: downloading a large test file through each link, then all together...");
            try
            {
                var report = await speedTest(new Progress<string>(m => AddLog("  " + m)));
                if (report.SuggestedWeights.Count > 1 && report.SuggestedWeights.Values.All(w => w > 0))
                {
                    var text = string.Join(", ", report.SuggestedWeights.Select(kv => $"{kv.Key} = {kv.Value:0.#}"));
                    AddLog($"  Suggested weights: {text}");
                    if (MessageBox.Show(this, $"Apply suggested weights?\n\n{text}", "DualLink speed test",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    {
                        applyWeights(report.SuggestedWeights);
                        AddLog("  Weights applied.");
                    }
                }
            }
            catch (Exception e)
            {
                AddLog($"  Speed test failed: {e.Message}");
            }
            finally
            {
                if (!IsDisposed) speed.Enabled = true;
            }
        };
        var rebalanceButton = new Button { Text = "Rebalance now", AutoSize = true };
        rebalanceButton.Click += (_, _) => AddLog($"Rebalance: {rebalance()} connection(s) moved.");
        buttons.Controls.AddRange([close, terminal, copy, test, diag, speed, rebalanceButton]);

        Controls.Add(log);
        Controls.Add(summary);
        Controls.Add(links);
        Controls.Add(buttons);
    }

    public void UpdateSnapshot(EngineSnapshot s)
    {
        if (IsDisposed) return;
        links.BeginUpdate();
        while (links.Items.Count < s.Links.Count) links.Items.Add(new ListViewItem(new string[7]));
        while (links.Items.Count > s.Links.Count) links.Items.RemoveAt(links.Items.Count - 1);
        for (var i = 0; i < s.Links.Count; i++)
        {
            var l = s.Links[i];
            var state = !l.Enabled ? "Disabled"
                : l.Available ? (string.IsNullOrEmpty(l.Status) ? "Up" : l.Status)
                : "Down" + (l.LastError != null ? $": {l.LastError}" : string.IsNullOrEmpty(l.Status) ? "" : $": {l.Status}");
            string[] cells =
            [
                l.Name, state, l.Active.ToString(), Format.Rate(l.DownRate), Format.Rate(l.UpRate),
                Format.Bytes(l.BytesDown), l.Weight.ToString("0.#"),
            ];
            var item = links.Items[i];
            for (var c = 0; c < cells.Length; c++)
                if (item.SubItems[c].Text != cells[c]) item.SubItems[c].Text = cells[c];
            item.ForeColor = l.Available ? SystemColors.WindowText : Color.Firebrick;
        }
        links.EndUpdate();

        var mode = s.Mode switch
        {
            BalanceMode.DirectOnly => "LAN only",
            BalanceMode.PhoneOnly => "Phone only",
            _ => "Balancing",
        };
        summary.Text = s.Running
            ? $"{mode}  -  total ↓ {Format.Rate(s.DownRate)}  ↑ {Format.Rate(s.UpRate)}\n" +
              $"Proxy 127.0.0.1:{s.Port} (HTTP and SOCKS5). Browsers/apps: tray > Windows system proxy. Everything: tray > Every app (virtual NIC)."
            : s.Error ?? "Stopped";
    }

    public void StartSpeedTest()
    {
        if (speed.Enabled) speed.PerformClick();
    }

    public void AddLog(string message)
    {
        FileLog.Write(message);
        AddLogScreenOnly(message);
    }

    public void AddLogScreenOnly(string message)
    {
        if (IsDisposed) return;
        if (log.TextLength > 60_000) log.Text = log.Text[^30_000..];
        log.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
    }
}
