namespace DualLink;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Elevated helper that owns the virtual NIC; no UI, no single-instance mutex.
        if (args.Length > 0 && args[0] == "--virtual-nic") return VirtualNicHelper.Run(args);

        using var mutex = new Mutex(true, @"Local\DualLink.Tray", out var first);
        if (!first)
        {
            MessageBox.Show("DualLink is already running (see the tray).", "DualLink",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        ApplicationConfiguration.Initialize();
        using var app = new TrayApp();
        Application.Run(app);
        return 0;
    }
}
