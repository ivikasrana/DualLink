using System.Runtime.InteropServices;
using DualLink.Core;

namespace DualLink;

internal sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon icon;
    private readonly Control ui = new();
    private readonly Engine engine;
    private readonly ToolStripMenuItem statusItem = new() { Enabled = false };
    private readonly ToolStripMenuItem modeBalance = new("Balance LAN + phone");
    private readonly ToolStripMenuItem modeDirect = new("LAN only");
    private readonly ToolStripMenuItem modePhone = new("Phone only");
    private readonly ToolStripMenuItem systemProxyItem = new("Browsers && desktop apps (Windows system proxy)");
    private readonly ToolStripMenuItem autoStartItem = new("Start with Windows");
    private readonly ToolStripMenuItem virtualNicItem = new("Every app (virtual NIC)");
    private readonly ToolStripMenuItem restoreItem = new("Restore last working settings");
    private string? lastWorkingJson;
    private readonly VirtualNicController virtualNic = new();
    private Settings settings;
    private StatusForm? statusForm;
    private SettingsForm? settingsForm;
    private (bool, bool, bool)? iconState;
    private IntPtr iconHandle;

    /// <summary>How long a tray notification stays on screen.</summary>
    private static readonly TimeSpan NotificationTime = TimeSpan.FromMilliseconds(2550);
    private System.Windows.Forms.Timer? notificationTimer;

    /// <summary>
    /// Shows a tray notification and closes it after <see cref="NotificationTime"/>. Windows 10/11 ignore the
    /// balloon timeout, so the notification is dismissed by hiding and re-showing the tray icon.
    /// </summary>
    private void Notify(string title, string text, ToolTipIcon kind)
    {
        if (icon == null) return;
        if (ui.InvokeRequired)
        {
            ui.BeginInvoke(() => Notify(title, text, kind));
            return;
        }
        notificationTimer?.Dispose();
        icon.ShowBalloonTip((int)NotificationTime.TotalMilliseconds, title, text, kind);
        var timer = new System.Windows.Forms.Timer { Interval = (int)NotificationTime.TotalMilliseconds };
        timer.Tick += (_, _) =>
        {
            timer.Dispose();
            if (notificationTimer == timer) notificationTimer = null;
            if (!icon.Visible) return; // exiting
            icon.Visible = false;
            icon.Visible = true;
        };
        notificationTimer = timer;
        timer.Start();
    }

    /// <param name="autoStartChecked">Program already checked/updated the logon task (don't prompt again).</param>
    /// <param name="autoStartProblem">What went wrong handing over to the Program Files copy, if anything.</param>
    public TrayApp(bool autoStartChecked = false, string? autoStartProblem = null)
    {
        ui.CreateControl(); // owns the UI thread for BeginInvoke
        settings = Core.Settings.Load(Paths.Settings);

        // A previous crash may have left Windows pointing at a dead proxy.
        if (!settings.SystemProxy) TryRun(SystemProxy.Disable);

        engine = new Engine(settings);
        engine.Updated += s => Post(() => OnUpdated(s));
        engine.Log += m =>
        {
            FileLog.Write(m);
            Post(() => statusForm?.AddLogScreenOnly(m));
        };
        FileLog.Write($"==== DualLink started from {Environment.ProcessPath}{(Elevation.IsElevated ? " (admin)" : "")}; settings: mode={settings.Mode} " +
                      $"weights LAN={(settings.LanAdapters.Count == 0 ? settings.DirectWeight.ToString() : string.Join("/", settings.LanAdapters.Select(a => $"{a.Name}:{a.Weight}")))} phone={settings.PhoneWeight} phone={settings.PhoneHost}:{settings.PhoneSocksPort}");
        engine.PhoneFound += info => Post(() => OnPhoneFound(info));
        virtualNic.Log += FileLog.Write;
        virtualNic.Exited += code => Post(() => OnVirtualNicExited(code));

        icon = new NotifyIcon { Text = "DualLink", Visible = true, ContextMenuStrip = BuildMenu() };
        icon.DoubleClick += (_, _) => ShowStatus();
        UpdateIcon(engine.Snapshot());

        try
        {
            engine.Start();
            if (settings.SystemProxy) TryRun(() => SystemProxy.Enable(settings.ListenPort));
            if (settings.VirtualNic) StartVirtualNic();
        }
        catch (Exception e)
        {
            Notify("DualLink could not start", e.Message, ToolTipIcon.Error);
        }

        if (string.IsNullOrWhiteSpace(settings.PhoneHost))
        {
            Notify("DualLink",
                "Start ProxyApp's server on the phone, connect USB tethering or its Wi-Fi, then use Find phone.",
                ToolTipIcon.Info);
            _ = FindPhoneAsync(quiet: true);
        }
        if (!autoStartChecked) _ = SyncAutoStartAsync();
        else if (autoStartProblem != null)
            Notify("Running from " + Path.GetDirectoryName(Environment.ProcessPath), autoStartProblem, ToolTipIcon.Warning);
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(statusItem);
        menu.Items.Add("Status...", null, (_, _) => ShowStatus());
        menu.Items.Add("Speed test...", null, (_, _) =>
        {
            ShowStatus();
            statusForm?.StartSpeedTest();
        });
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Rebalance now (move open connections to the weights)", null, (_, _) => engine.Rebalance());
        modeBalance.Click += (_, _) => SetMode(BalanceMode.Balance);
        modeDirect.Click += (_, _) => SetMode(BalanceMode.DirectOnly);
        modePhone.Click += (_, _) => SetMode(BalanceMode.PhoneOnly);
        menu.Items.AddRange([modeBalance, modeDirect, modePhone]);
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add(new ToolStripMenuItem("Who uses the balancer:") { Enabled = false });
        systemProxyItem.ToolTipText = "Sets the Windows proxy to DualLink: Edge, Chrome, Firefox (default settings), " +
                                      "Store apps and most desktop apps follow it.";
        systemProxyItem.Click += (_, _) => ToggleSystemProxy();
        menu.Items.Add(systemProxyItem);
        var terminal = new ToolStripMenuItem("Command line (terminal with proxy set)");
        terminal.DropDownItems.Add("Open PowerShell", null, (_, _) => TryRun(() => ProxyTerminal.OpenPowerShell(settings.ListenPort)));
        terminal.DropDownItems.Add("Open Command Prompt", null, (_, _) => TryRun(() => ProxyTerminal.OpenCmd(settings.ListenPort)));
        terminal.DropDownItems.Add(new ToolStripSeparator());
        terminal.DropDownItems.Add("Copy variables for PowerShell", null, (_, _) => Clipboard.SetText(ProxyEnvironment.PowerShell(settings.ListenPort)));
        terminal.DropDownItems.Add("Copy variables for cmd", null, (_, _) => Clipboard.SetText(ProxyEnvironment.Cmd(settings.ListenPort)));
        terminal.DropDownItems.Add("Copy variables for bash / WSL", null, (_, _) => Clipboard.SetText(ProxyEnvironment.Bash(settings.ListenPort)));
        menu.Items.Add(terminal);
        menu.Items.Add("Copy proxy address (for an app's own proxy setting)", null,
            (_, _) => Clipboard.SetText($"127.0.0.1:{settings.ListenPort}"));
        virtualNicItem.ToolTipText = "Adds a \"DualLink\" network adapter (needs admin) that sends every app's TCP " +
                                     "through the balancer. UDP/DNS go out over the LAN. IPv6 is turned off while it runs.";
        virtualNicItem.Click += (_, _) => ToggleVirtualNic();
        menu.Items.Add(virtualNicItem);
        menu.Items.Add(new ToolStripSeparator());

        var adminTerminal = new ToolStripMenuItem("Terminal (Admin)")
        {
            ToolTipText = Elevation.IsElevated
                ? "Opens Windows Terminal as administrator. DualLink runs as admin, so there is no UAC prompt."
                : "Opens Windows Terminal as administrator (UAC prompt). Turn on Start with Windows to skip the prompt.",
        };
        adminTerminal.Click += (_, _) => TryRun(AdminTerminal.Open);
        menu.Items.Add(adminTerminal);
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Find phone now", null, (_, _) => _ = FindPhoneAsync(quiet: false));
        menu.Items.Add("Settings...", null, (_, _) => ShowSettings());
        restoreItem.Click += async (_, _) => await RestoreLastWorkingAsync();
        menu.Items.Add(restoreItem);
        autoStartItem.Click += (_, _) => ToggleAutoStart();
        menu.Items.Add(autoStartItem);
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        menu.Opening += (_, _) => RefreshMenu();
        return menu;
    }

    private void RefreshMenu()
    {
        modeBalance.Checked = settings.Mode == BalanceMode.Balance;
        modeDirect.Checked = settings.Mode == BalanceMode.DirectOnly;
        modePhone.Checked = settings.Mode == BalanceMode.PhoneOnly;
        systemProxyItem.Checked = settings.SystemProxy;
        autoStartItem.Checked = settings.StartWithWindows;
        virtualNicItem.Checked = settings.VirtualNic && virtualNic.Running;
        restoreItem.Enabled = File.Exists(Paths.LastWorking);
        restoreItem.ToolTipText = restoreItem.Enabled
            ? $"Saved {File.GetLastWriteTime(Paths.LastWorking):yyyy-MM-dd HH:mm}, when every link was carrying traffic."
            : "Saved automatically once every link has carried traffic.";
    }

    private DateTime lastSnapshotLog = DateTime.MinValue;
    private string lastAvailability = "";

    private void LogSnapshot(EngineSnapshot s)
    {
        var availability = string.Join(",", s.Links.Select(l => l.Available));
        var busy = s.Links.Any(l => l.Active > 0 || l.DownRate > 10_000);
        if (availability == lastAvailability && (!busy || DateTime.Now - lastSnapshotLog < TimeSpan.FromSeconds(5))) return;
        lastAvailability = availability;
        lastSnapshotLog = DateTime.Now;
        FileLog.Write($"STAT mode={s.Mode} total={Format.Rate(s.DownRate)} | " + string.Join(" | ", s.Links.Select(l =>
            $"{l.Name}: {(l.Available ? "up" : "DOWN")} w={l.Weight:0.#} conns={l.Active} {Format.Rate(l.DownRate)} " +
            $"total={Format.Bytes(l.BytesDown)} '{l.Status}'{(l.LastError != null ? $" err='{l.LastError}'" : "")}")));
    }

    private void OnUpdated(EngineSnapshot s)
    {
        LogSnapshot(s);
        RememberIfWorking(s);
        var parts = s.Links.Select(l => $"{Short(l.Name)} {Format.Rate(l.DownRate)}");
        statusItem.Text = s.Running
            ? $"↓ {Format.Rate(s.DownRate)}   ({string.Join(" | ", parts)})"
            : s.Error ?? "Stopped";
        var tip = $"DualLink ↓ {Format.Rate(s.DownRate)}\n" + string.Join("\n", s.Links.Select(l =>
            $"{Short(l.Name)}: {(l.Available ? $"{Format.Rate(l.DownRate)}, {l.Active} conn" : "down")}"));
        icon.Text = tip.Length > 127 ? tip[..127] : tip;
        UpdateIcon(s);
        statusForm?.UpdateSnapshot(s);
    }

    /// <summary>Keeps a copy of the settings whenever the current setup is proven to work.</summary>
    private void RememberIfWorking(EngineSnapshot s)
    {
        if (!Core.Settings.IsWorking(s)) return;
        var copy = settings.Clone();
        copy.VirtualNic = settings.VirtualNic && virtualNic.Running;
        var json = copy.ToJson();
        if (json == lastWorkingJson) return;
        try
        {
            if (File.Exists(Paths.LastWorking) && File.ReadAllText(Paths.LastWorking) == json)
            {
                lastWorkingJson = json;
                return;
            }
            copy.Save(Paths.LastWorking);
            lastWorkingJson = json;
            FileLog.Write($"Saved last working settings to {Paths.LastWorking}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private async Task RestoreLastWorkingAsync()
    {
        if (!File.Exists(Paths.LastWorking)) return;
        var saved = Core.Settings.Load(Paths.LastWorking);
        if (MessageBox.Show($"Restore the settings saved {File.GetLastWriteTime(Paths.LastWorking):yyyy-MM-dd HH:mm}?\n\n" +
                            $"Phone {saved.PhoneHost}:{saved.PhoneSocksPort}, LAN " +
                            (saved.LanAdapters.Count == 0 ? $"automatic (weight {saved.DirectWeight})" : string.Join(", ", saved.LanAdapters.Select(a => $"{a.Name} (weight {a.Weight})"))) +
                            $", phone weight {saved.PhoneWeight}, mode {saved.Mode}" +
                            $"{(saved.SystemProxy ? ", system proxy on" : "")}{(saved.VirtualNic ? ", virtual NIC on" : "")}",
                "DualLink", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        var oldPort = settings.ListenPort;
        var wasProxy = settings.SystemProxy;
        var wasNic = settings.VirtualNic && virtualNic.Running;
        saved.StartWithWindows = settings.StartWithWindows; // a Windows registry setting, not part of the network setup
        settings = saved;
        Save();
        FileLog.Write("Restored last working settings");
        try
        {
            await engine.ApplyAsync(settings);
            if (settings.SystemProxy && (!wasProxy || oldPort != settings.ListenPort)) SystemProxy.Enable(settings.ListenPort);
            else if (!settings.SystemProxy && wasProxy) SystemProxy.Disable();
            if (wasNic && (!settings.VirtualNic || oldPort != settings.ListenPort)) virtualNic.Stop();
            if (settings.VirtualNic && (!wasNic || oldPort != settings.ListenPort)) StartVirtualNic();
            Notify("DualLink", "Last working settings restored.", ToolTipIcon.Info);
        }
        catch (Exception e)
        {
            Notify("DualLink", e.Message, ToolTipIcon.Error);
        }
    }

    private static string Short(string name) =>
        name == Engine.AutoLanName ? "LAN" : name.StartsWith("Direct: ") ? name["Direct: ".Length..] : "Phone";

    private void SetMode(BalanceMode mode)
    {
        FileLog.Write($"Mode -> {mode}");
        settings.Mode = mode;
        engine.SetMode(mode);
        Save();
    }

    private void ToggleSystemProxy()
    {
        settings.SystemProxy = !settings.SystemProxy;
        TryRun(() =>
        {
            if (settings.SystemProxy) SystemProxy.Enable(settings.ListenPort);
            else SystemProxy.Disable();
        });
        Save();
    }

    private void ToggleVirtualNic()
    {
        settings.VirtualNic = !(settings.VirtualNic && virtualNic.Running);
        FileLog.Write($"Virtual NIC -> {(settings.VirtualNic ? "on" : "off")}");
        if (settings.VirtualNic) StartVirtualNic();
        else virtualNic.Stop();
        Save();
    }

    private void StartVirtualNic()
    {
        if (!engine.Running)
        {
            Notify("DualLink", "The local proxy is not running, so the virtual NIC was not started.",
                ToolTipIcon.Warning);
            return;
        }
        string? problem;
        try
        {
            problem = virtualNic.Start(settings.ListenPort);
        }
        catch (Exception e)
        {
            FileLog.Write($"Virtual NIC start crashed: {e}");
            problem = e.Message;
        }
        if (problem == null)
        {
            Notify("Virtual NIC",
                "Every app's internet traffic now goes through DualLink. Turn it off from the tray menu.",
                ToolTipIcon.Info);
            return;
        }
        FileLog.Write($"Virtual NIC: {problem}");
        settings.VirtualNic = false;
        Save();
        Notify("Virtual NIC not started", problem, ToolTipIcon.Warning);
    }

    private void OnVirtualNicExited(int code)
    {
        var why = code switch
        {
            3 => "tun2socks.exe or wintun.dll is missing.",
            4 => "The adapter did not come up.",
            5 => "tun2socks stopped.",
            _ => $"The helper exited with code {code}.",
        };
        Notify("Virtual NIC stopped", why + $" Details in {FileLog.Path}", ToolTipIcon.Warning);
        settings.VirtualNic = false;
        Save();
    }

    private async void ToggleAutoStart()
    {
        var enable = !settings.StartWithWindows;
        autoStartItem.Enabled = false;
        try
        {
            var problem = await Task.Run(() => AutoStart.Set(enable));
            FileLog.Write($"Start with Windows -> {(enable ? "on" : "off")}: {problem ?? "ok"}");
            if (problem != null)
            {
                Notify("Start with Windows", problem, ToolTipIcon.Warning);
                return;
            }
            settings.StartWithWindows = enable;
            Save();
            if (enable)
                Notify("Start with Windows",
                    "DualLink will start as administrator when you sign in: no UAC prompt for the virtual NIC or Terminal (Admin).",
                    ToolTipIcon.Info);
        }
        catch (Exception e)
        {
            FileLog.Write($"Start with Windows failed: {e}");
            Notify("Start with Windows", e.Message, ToolTipIcon.Error);
        }
        finally
        {
            autoStartItem.Enabled = true;
            autoStartItem.Checked = settings.StartWithWindows;
        }
    }

    /// <summary>
    /// Moves an older "Start with Windows" setup (registry Run entry) to the logon task, and points the task at
    /// this build after DualLink was updated. Costs one UAC prompt, only when something changed.
    /// </summary>
    private async Task SyncAutoStartAsync()
    {
        if (!settings.StartWithWindows) return;
        try
        {
            if (!await Task.Run(AutoStart.NeedsUpdate)) return;
            FileLog.Write("Start with Windows: registering the logon task for this build");
            var problem = await Task.Run(() => AutoStart.Set(true));
            if (problem != null)
            {
                FileLog.Write($"Start with Windows: {problem}");
                Notify("Start with Windows not updated", problem, ToolTipIcon.Warning);
            }
        }
        catch (Exception e)
        {
            FileLog.Write($"Start with Windows check failed: {e}");
        }
    }

    private async Task FindPhoneAsync(bool quiet)
    {
        var s = settings.Clone();
        var info = await Task.Run(() => PhoneDiscovery.FindAsync(s.PhoneHost, s.PhoneHttpPort, scanSubnets: !quiet,
            log: FileLog.Write, onlyAdapterId: s.PhoneAdapterId));
        if (info == null)
        {
            if (!quiet)
                Notify("Phone not found",
                    "Check that ProxyApp's server is running and USB tethering or its Wi-Fi is connected. " +
                    "Or use Settings > Pair manually and type the SOCKS5 address shown in ProxyApp.", ToolTipIcon.Warning);
            return;
        }
        OnPhoneFound(info);
    }

    private void OnPhoneFound(PhoneInfo info)
    {
        settings.PhoneHost = info.Host;
        settings.PhoneSocksPort = info.SocksPort;
        settings.PhoneHttpPort = info.HttpPort;
        Save();
        _ = engine.ApplyAsync(settings);
        var keyNote = info.Auth && string.IsNullOrWhiteSpace(settings.PhoneKey)
            ? " It needs a pairing key: open Settings > Pair manually and type the Password ProxyApp shows."
            : "";
        Notify("Phone found", $"ProxyApp at {info.Host}:{info.SocksPort}.{keyNote}",
            keyNote.Length > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
        settingsForm?.PhoneFound(info);
    }

    private void ApplyWeights(IReadOnlyDictionary<string, double> weights)
    {
        FileLog.Write("Applying weights: " + string.Join(", ", weights.Select(kv => $"{kv.Key}={kv.Value}")));
        settings = engine.WithWeights(settings, weights);
        Save();
        _ = engine.ApplyAsync(settings);
    }

    private void ShowStatus()
    {
        if (statusForm is { IsDisposed: false })
        {
            statusForm.Activate();
            return;
        }
        statusForm = new StatusForm(() => settings.ListenPort, () => engine.TestLinksAsync(), engine.Diagnostics,
            progress => engine.SpeedTestAsync(progress), ApplyWeights, engine.Rebalance);
        statusForm.FormClosed += (_, _) => statusForm = null;
        statusForm.UpdateSnapshot(engine.Snapshot());
        statusForm.Show();
    }

    private void ShowSettings()
    {
        if (settingsForm is { IsDisposed: false })
        {
            settingsForm.Activate();
            return;
        }
        settingsForm = new SettingsForm(settings.Clone(), engine.ListAdapters(), engine.DirectAdapter);
        settingsForm.FormClosed += (_, _) => settingsForm = null;
        settingsForm.Saved += async next =>
        {
            var oldPort = settings.ListenPort;
            settings = next;
            Save();
            try
            {
                await engine.ApplyAsync(settings);
                if (settings.SystemProxy && oldPort != settings.ListenPort) SystemProxy.Enable(settings.ListenPort);
                if (settings.VirtualNic && virtualNic.Running && oldPort != settings.ListenPort)
                {
                    virtualNic.Stop();
                    StartVirtualNic();
                }
            }
            catch (Exception e)
            {
                Notify("DualLink", e.Message, ToolTipIcon.Error);
            }
        };
        settingsForm.Show();
    }

    private void Save() => TryRun(() => settings.Save(Paths.Settings));

    private void Post(Action action)
    {
        if (ui.IsDisposed) return;
        try
        {
            ui.BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void TryRun(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Notify("DualLink", e.Message, ToolTipIcon.Error);
        }
    }

    // ---- icon: two bars, left = LAN, right = phone; green when usable ----

    private void UpdateIcon(EngineSnapshot s)
    {
        var lan = s.Links.Any(l => l.Name.StartsWith("Direct") && l.Available);
        var phone = s.Links.Any(l => l.Name == Engine.PhoneName && l.Available);
        var state = (s.Running, lan, phone);
        if (iconState == state) return;
        iconState = state;

        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var back = new SolidBrush(s.Running ? Color.FromArgb(30, 41, 59) : Color.FromArgb(120, 30, 30));
            g.FillEllipse(back, 0, 0, 31, 31);
            using var on = new SolidBrush(Color.FromArgb(34, 197, 94));
            using var off = new SolidBrush(Color.FromArgb(100, 116, 139));
            g.FillRectangle(lan ? on : off, 8, 7, 6, 18);
            g.FillRectangle(phone ? on : off, 18, 7, 6, 18);
        }
        var handle = bitmap.GetHicon();
        var old = icon.Icon;
        icon.Icon = Icon.FromHandle(handle);
        old?.Dispose();
        if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
        iconHandle = handle;
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    protected override void ExitThreadCore()
    {
        icon.Visible = false;
        virtualNic.Dispose(); // remove the adapter and routes before the proxy goes away
        if (settings.SystemProxy) TryRun(SystemProxy.Disable); // never leave Windows pointing at a dead port
        statusForm?.Close();
        settingsForm?.Close();
        try
        {
            engine.StopAsync().Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
        }
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            icon.Dispose();
            ui.Dispose();
            if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
        }
        base.Dispose(disposing);
    }
}
