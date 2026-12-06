namespace DualLink;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Elevated helper that owns the virtual NIC; no UI, no single-instance mutex.
        if (args.Length > 0 && args[0] == "--virtual-nic") return VirtualNicHelper.Run(args);
        // Elevated one-shot that registers / removes the "Start with Windows" logon task.
        if (args.Length > 0 && args[0] == "--autostart") return AutoStart.RunElevated(args);

        if (TrayInstance.IsRunning())
        {
            MessageBox.Show("DualLink is already running (see the tray).", "DualLink",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        // Started from dist with Start with Windows on: update the Program Files copy if needed and let the logon
        // task start it as admin, so it is always that copy that runs.
        string? autoStartProblem = null;
        var autoStartChecked = false;
        if (!Elevation.IsElevated && !AutoStart.IsInstalledCopy && Core.Settings.Load(Paths.Settings).StartWithWindows)
        {
            autoStartChecked = true;
            if (AutoStart.HandOff(TrayInstance.IsRunning, out autoStartProblem)) return 0;
        }

        Mutex? mutex = null;
        var first = false;
        try
        {
            mutex = new Mutex(true, TrayInstance.MutexName, out first);
        }
        catch (UnauthorizedAccessException)
        {
            // The running copy is elevated (started by the logon task); a normal process can't open its mutex.
        }
        using var owned = mutex;
        if (!first)
        {
            MessageBox.Show("DualLink is already running (see the tray).", "DualLink",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        ApplicationConfiguration.Initialize();
        using var app = new TrayApp(autoStartChecked, autoStartProblem);
        Application.Run(app);
        return 0;
    }
}

internal static class TrayInstance
{
    public const string MutexName = @"Local\DualLink.Tray";

    /// <summary>True when a DualLink tray (elevated or not) is running in this session.</summary>
    public static bool IsRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(MutexName, out var m)) return false;
            m.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // exists, but belongs to an elevated copy
        }
    }
}
