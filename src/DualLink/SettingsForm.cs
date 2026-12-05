using DualLink.Core;

namespace DualLink;

internal sealed class SettingsForm : Form
{
    private readonly Settings settings;
    private readonly TextBox phoneHost = new() { Width = 180 };
    private readonly NumericUpDown socksPort = Port();
    private readonly NumericUpDown httpPort = Port();
    private readonly TextBox phoneKey = new() { Width = 180, UseSystemPasswordChar = true };
    private readonly CheckBox autoFind = new() { Text = "Look for the phone automatically when it moves", AutoSize = true };
    private readonly DataGridView lanGrid = new()
    {
        Width = 560,
        Height = 130,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        BackgroundColor = SystemColors.Window,
        EditMode = DataGridViewEditMode.EditOnEnter,
    };
    private readonly ComboBox phoneAdapter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 380 };
    private readonly IReadOnlyList<AdapterInfo> adapters;
    private readonly NumericUpDown phoneWeight = Weight();
    private readonly NumericUpDown listenPort = Port();
    private readonly Label hint = new() { AutoSize = true, MaximumSize = new Size(520, 0), ForeColor = Color.DimGray };
    private readonly Button find = new() { Text = "Find phone", AutoSize = true };

    public event Action<Settings>? Saved;

    public SettingsForm(Settings settings, IReadOnlyList<AdapterInfo> adapters, AdapterInfo? autoAdapter)
    {
        this.settings = settings;
        this.adapters = adapters;
        Text = "DualLink settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9f);
        Padding = new Padding(12);

        phoneHost.Text = settings.PhoneHost;
        socksPort.Value = settings.PhoneSocksPort;
        httpPort.Value = settings.PhoneHttpPort;
        phoneKey.Text = settings.PhoneKey;
        autoFind.Checked = settings.AutoFindPhone;
        phoneWeight.Value = (decimal)Math.Clamp(settings.PhoneWeight, 0, 10);
        listenPort.Value = settings.ListenPort;

        FillLanGrid(settings, adapters, autoAdapter);
        var autoNote = "If none is ticked, or none of the ticked ones is connected, DualLink uses the automatic pick " +
                       $"({autoAdapter?.Name ?? "none found"}).";
        AdapterChoice.Fill(phoneAdapter, adapters, settings.PhoneAdapterId,
            "Automatic (the adapter on the phone's network)");

        var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var showKey = new CheckBox { Text = "Show", AutoSize = true };
        showKey.CheckedChanged += (_, _) => phoneKey.UseSystemPasswordChar = !showKey.Checked;
        var paste = new Button { Text = "Paste pair link", AutoSize = true };
        paste.Click += (_, _) => PastePairLink();
        var manual = new Button { Text = "Pair manually...", AutoSize = true };
        manual.Click += (_, _) => PairManually();
        find.Click += async (_, _) => await FindAsync();

        Section(grid, "Phone (ProxyApp server)");
        Row(grid, "Phone address", Flow(phoneHost, find, manual, paste));
        Row(grid, "PC adapter to phone", phoneAdapter);
        Row(grid, "SOCKS5 port", socksPort);
        Row(grid, "Info/HTTP port", httpPort);
        Row(grid, "Pairing key", Flow(phoneKey, showKey));
        Row(grid, "", autoFind);
        Row(grid, "", hint);

        Section(grid, "Internet adapters to merge (LAN, Wi-Fi, USB tether...)");
        Row(grid, "", lanGrid);
        Row(grid, "", new Label
        {
            AutoSize = true,
            MaximumSize = new Size(560, 0),
            ForeColor = Color.DimGray,
            Text = "Tick 1, 2, 3 or more adapters; each one becomes its own link and connections are spread over all " +
                   "of them plus the phone. Each adapter needs its own internet (a default gateway), e.g. a second " +
                   "router's Wi-Fi or a phone's plain USB tethering. Do NOT tick the Wi-Fi that is joined to the " +
                   "phone's hotspot: that is the same mobile data as the Phone link. Set each link's share in the " +
                   "Weight column. " + autoNote,
        });

        Section(grid, "Balancing");
        Row(grid, "Phone weight", phoneWeight);
        Row(grid, "", new Label
        {
            AutoSize = true,
            MaximumSize = new Size(520, 0),
            ForeColor = Color.DimGray,
            Text = "New connections go to the link with the fewest active connections per weight. " +
                   "Example: LAN weight 4 (in the list above), phone 1 gives LAN about 80% of new connections. 0 turns a " +
                   "link off. Connections already open stay where they are, so restart a running download to see a change.",
        });

        Section(grid, "Local proxy");
        Row(grid, "Port on 127.0.0.1", listenPort);

        var save = new Button { Text = "Save", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true };
        save.Click += (_, _) => Save();
        cancel.Click += (_, _) => Close();
        AcceptButton = save;
        CancelButton = cancel;
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([cancel, save]);
        grid.Controls.Add(buttons, 0, grid.RowCount);
        grid.SetColumnSpan(buttons, 2);

        Controls.Add(grid);
        hint.Text = "Turn on USB tethering (or join the phone's hotspot) and start the server in ProxyApp, then press Find phone. " +
                    "No camera for the QR code? Use Pair manually and type the SOCKS5 address and Password shown in ProxyApp. " +
                    "Pick \"PC adapter to phone\" to choose USB tethering or Wi-Fi.";
        var note = Adapters.PhoneRouteNote(adapters, settings.PhoneHost, settings.PhoneAdapterId);
        if (note != null) hint.Text = "Problem: " + note + ".";
    }

    public void PhoneFound(PhoneInfo info)
    {
        if (IsDisposed) return;
        phoneHost.Text = info.Host;
        socksPort.Value = info.SocksPort;
        httpPort.Value = info.HttpPort;
        hint.Text = info.Auth
            ? $"Found ProxyApp at {info.Host}. It requires a pairing key (\"Only paired devices\" is on): paste its pair link or type the key."
            : $"Found ProxyApp at {info.Host} (SOCKS5 {info.SocksPort}).";
    }

    private async Task FindAsync()
    {
        find.Enabled = false;
        hint.Text = "Searching (gateways, then every address of the PC's small networks)...";
        try
        {
            var lines = new List<string>();
            var only = (phoneAdapter.SelectedItem as AdapterChoice)?.Id;
            var info = await Task.Run(() => PhoneDiscovery.FindAsync(phoneHost.Text, (int)httpPort.Value,
                scanSubnets: true, log: m => { lock (lines) lines.Add(m); FileLog.Write(m); }, adapters: adapters,
                onlyAdapterId: only));
            if (IsDisposed) return;
            if (info != null) PhoneFound(info);
            else hint.Text = "No ProxyApp server found. Is the server started on the phone, and is USB tethering / its Wi-Fi connected? " +
                             "Use Pair manually to type the address.\n" + string.Join("\n", lines.Take(3));
        }
        finally
        {
            find.Enabled = true;
        }
    }

    private void PastePairLink()
    {
        var pair = PairLink.Parse(Clipboard.ContainsText() ? Clipboard.GetText() : null);
        if (pair == null)
        {
            hint.Text = "The clipboard does not hold a proxyapp://pair link. In ProxyApp, share or copy the pairing link.";
            return;
        }
        phoneHost.Text = pair.Host;
        httpPort.Value = pair.HttpPort;
        socksPort.Value = pair.SocksPort;
        phoneKey.Text = pair.Key ?? "";
        hint.Text = $"Pair link loaded for {pair.Host}.";
    }

    private void FillLanGrid(Settings s, IReadOnlyList<AdapterInfo> list, AdapterInfo? autoAdapter)
    {
        lanGrid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Use", FillWeight = 12 });
        lanGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Adapter", ReadOnly = true, FillWeight = 35 });
        lanGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Address / gateway", ReadOnly = true, FillWeight = 55 });
        lanGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Weight", FillWeight = 15 });
        foreach (var a in list)
        {
            var saved = s.LanAdapters.FirstOrDefault(c => c.Id == a.Id);
            // Nothing ticked yet: show the automatic pick ticked, with its weight, so there is one place to edit it.
            if (s.LanAdapters.Count == 0 && a.Id == autoAdapter?.Id)
                saved = new LanAdapterChoice { Id = a.Id, Name = a.Name, Weight = s.DirectWeight };
            var isPhone = System.Net.IPAddress.TryParse(s.PhoneHost, out var phoneIp)
                          && (a.Gateway?.Equals(phoneIp) == true || a.Contains(phoneIp));
            var detail = (isPhone ? "PHONE'S NETWORK (same data as Phone link)  " : "") +
                         $"{a.Address}/{a.PrefixLength} " + (a.Gateway != null ? $"gw {a.Gateway}" : "(no gateway)") +
                         $"  {a.Description}";
            var i = lanGrid.Rows.Add(saved != null, a.Name, detail, (saved?.Weight ?? 1).ToString("0.#"));
            lanGrid.Rows[i].Tag = a.Id;
            if (a.Gateway == null) lanGrid.Rows[i].DefaultCellStyle.ForeColor = Color.Gray;
            if (isPhone) lanGrid.Rows[i].DefaultCellStyle.ForeColor = Color.Firebrick;
        }
        // Keep ticked adapters that are unplugged right now, so saving does not drop them.
        foreach (var c in s.LanAdapters.Where(c => list.All(a => a.Id != c.Id)))
        {
            var i = lanGrid.Rows.Add(true, c.Name.Length > 0 ? c.Name : c.Id, "(not connected now)", c.Weight.ToString("0.#"));
            lanGrid.Rows[i].Tag = c.Id;
            lanGrid.Rows[i].DefaultCellStyle.ForeColor = Color.Gray;
        }
    }

    private void PairManually()
    {
        var s = settings.Clone();
        s.PhoneHost = phoneHost.Text.Trim();
        s.PhoneSocksPort = (int)socksPort.Value;
        s.PhoneHttpPort = (int)httpPort.Value;
        s.PhoneKey = phoneKey.Text.Trim();
        s.PhoneAdapterId = (phoneAdapter.SelectedItem as AdapterChoice)?.Id ?? "";
        using var form = new PairForm(s, adapters);
        form.Paired += (host, socks, http, key, adapterId) =>
        {
            phoneHost.Text = host;
            socksPort.Value = socks;
            httpPort.Value = http;
            phoneKey.Text = key;
            AdapterChoice.Fill(phoneAdapter, adapters, adapterId, "Automatic (the adapter on the phone's network)");
            hint.Text = $"Phone set to {host}:{socks}. Press Save.";
        };
        form.ShowDialog(this);
    }

    private void Save()
    {
        settings.PhoneHost = phoneHost.Text.Trim();
        settings.PhoneSocksPort = (int)socksPort.Value;
        settings.PhoneHttpPort = (int)httpPort.Value;
        settings.PhoneKey = phoneKey.Text.Trim();
        settings.AutoFindPhone = autoFind.Checked;
        settings.PhoneAdapterId = (phoneAdapter.SelectedItem as AdapterChoice)?.Id ?? "";
        lanGrid.EndEdit();
        settings.LanAdapters = lanGrid.Rows.Cast<DataGridViewRow>()
            .Where(r => r.Cells[0].Value is true)
            .Select(r => new LanAdapterChoice
            {
                Id = (string)r.Tag!,
                Name = (string)r.Cells[1].Value!,
                Weight = double.TryParse(Convert.ToString(r.Cells[3].Value), out var w) ? Math.Clamp(w, 0, 100) : 1,
            })
            .ToList();
        settings.DirectAdapterId = "";
        settings.PhoneWeight = (double)phoneWeight.Value;
        settings.ListenPort = (int)listenPort.Value;
        Saved?.Invoke(settings);
        Close();
    }

    private static void Section(TableLayoutPanel grid, string title)
    {
        var label = new Label
        {
            Text = title,
            AutoSize = true,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Padding = new Padding(0, 10, 0, 2),
        };
        grid.Controls.Add(label, 0, grid.RowCount);
        grid.SetColumnSpan(label, 2);
        grid.RowCount++;
    }

    private static void Row(TableLayoutPanel grid, string label, Control control)
    {
        grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 8, 0) },
            0, grid.RowCount);
        grid.Controls.Add(control, 1, grid.RowCount);
        grid.RowCount++;
    }

    private static FlowLayoutPanel Flow(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        panel.Controls.AddRange(controls);
        return panel;
    }

    private static NumericUpDown Port() => new() { Minimum = 1, Maximum = 65535, Width = 90 };

    private static NumericUpDown Weight() =>
        new() { Minimum = 0, Maximum = 10, DecimalPlaces = 1, Increment = 0.5m, Width = 90 };
}
