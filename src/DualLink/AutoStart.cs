using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace DualLink;

internal static class Elevation
{
    /// <summary>True when this process runs with admin rights (under UAC: the elevated token).</summary>
    public static bool IsElevated { get; } = Check();

    private static bool Check()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

/// <summary>
/// "Start with Windows" = a Task Scheduler logon task with "Run with highest privileges". DualLink then starts
/// elevated without a UAC prompt, so the virtual NIC and Terminal (Admin) open without one too. You approve UAC
/// once, when the option is turned on (or after DualLink was updated).
/// <para>
/// The task starts a copy in %ProgramFiles%\DualLink, not dist\DualLink.exe: a task that silently runs a
/// user-writable exe as admin would let any program replace that exe and get admin rights. The dist folder may
/// also be on a mapped or subst drive, which elevated processes can't see.
/// </para>
/// </summary>
internal static class AutoStart
{
    private const string TaskName = "DualLink";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "DualLink";
    private const string ElevatedArg = "--autostart";

    public static string InstallFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DualLink");

    private static string InstalledExe => Path.Combine(InstallFolder, "DualLink.exe");

    private static string Schtasks => Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    /// <summary>Turns autostart on or off. Returns null on success, otherwise a message for the user.</summary>
    public static string? Set(bool enabled)
    {
        if (Environment.ProcessPath is not { } exe) return "Cannot find DualLink.exe";
        var user = CurrentUser();
        int code;
        if (Elevation.IsElevated)
        {
            code = Apply(enabled, AppContext.BaseDirectory, user);
        }
        else
        {
            // Elevate a local copy: an elevated process can't see mapped/subst drives (same reason as the NIC helper).
            string helperExe;
            try
            {
                helperExe = VirtualNicController.PrepareHelperCopy(exe);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return $"Could not copy DualLink to {VirtualNicController.HelperFolder}: {e.Message}";
            }
            var psi = new ProcessStartInfo(helperExe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = VirtualNicController.HelperFolder,
            };
            psi.ArgumentList.Add(ElevatedArg);
            psi.ArgumentList.Add(enabled ? "on" : "off");
            psi.ArgumentList.Add(user);
            try
            {
                using var p = Process.Start(psi);
                if (p == null) return "Could not start DualLink as administrator";
                p.WaitForExit();
                code = p.ExitCode;
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223)
            {
                return "Administrator permission was declined, so Start with Windows was not changed.";
            }
        }

        var log = Elevation.IsElevated ? FileLog.Path : VirtualNicController.HelperLog;
        switch (code)
        {
            case 0:
                break;
            case 10:
                return $"Could not copy DualLink to {InstallFolder}. If DualLink is running from there, exit it first. Details in {log}";
            case 11:
                return $"Task Scheduler refused the DualLink task. Details in {log}";
            default:
                return $"Changing Start with Windows failed (code {code}). Details in {log}";
        }

        // The old autostart entry started DualLink without admin rights; the task replaces it.
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(RunValue, throwOnMissingValue: false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException or IOException)
        {
            FileLog.Write($"[autostart] could not remove the old Run entry: {e.Message}");
        }
        return null;
    }

    /// <summary>True when this process is the copy in Program Files that the logon task starts.</summary>
    public static bool IsInstalledCopy =>
        Environment.ProcessPath is { } exe && SamePath(exe, InstalledExe);

    /// <summary>
    /// Updates the Program Files copy when needed (UAC prompt only then), starts it as admin through the logon task
    /// (no prompt) and waits for its tray. Returns true when it took over and this process should exit; otherwise
    /// <paramref name="problem"/> says why (null = nothing went wrong, e.g. nothing to hand over to).
    /// </summary>
    public static bool HandOff(Func<bool> trayRunning, out string? problem)
    {
        problem = null;
        if (IsInstalledCopy) return false;
        if (NeedsUpdate())
        {
            FileLog.Write("[autostart] updating the copy in Program Files before handing over");
            problem = Set(true);
            if (problem != null)
            {
                FileLog.Write($"[autostart] {problem}");
                return false;
            }
        }
        var (code, output) = RunSchtasks("/run", "/tn", TaskName);
        FileLog.Write($"[autostart] starting {InstalledExe} through the logon task: schtasks /run -> {code}: {output}");
        if (code != 0)
        {
            problem = $"Could not start {InstalledExe} through Task Scheduler ({output}), so DualLink runs from here.";
            return false;
        }
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (trayRunning()) return true;
            Thread.Sleep(250);
        }
        problem = $"{InstalledExe} did not start within 15 s, so DualLink runs from here.";
        FileLog.Write($"[autostart] {problem}");
        return false;
    }

    /// <summary>
    /// True when autostart is on but the task is missing (e.g. set up by an older DualLink) or would start an
    /// older copy than the one running now.
    /// </summary>
    public static bool NeedsUpdate()
    {
        if (!TaskExists() || !File.Exists(InstalledExe)) return true;
        if (Environment.ProcessPath is not { } exe || SamePath(exe, InstalledExe)) return false;
        return Differs(exe, InstalledExe);
    }

    /// <summary>Entry point of the elevated <c>--autostart on|off user</c> process.</summary>
    public static int RunElevated(string[] args)
    {
        if (args.Length < 3 || args[1] is not ("on" or "off")) return 2;
        return Apply(args[1] == "on", AppContext.BaseDirectory, args[2]);
    }

    private static int Apply(bool enabled, string sourceFolder, string user)
    {
        void Log(string m) => FileLog.Write($"[autostart] {m}");
        return enabled ? Install() : Uninstall();

        int Install()
        {
            try
            {
                if (!SamePath(sourceFolder, InstallFolder))
                {
                    CopyIfChanged(Path.Combine(sourceFolder, "DualLink.exe"), InstalledExe);
                    var tun = Path.Combine(sourceFolder, "tun");
                    if (Directory.Exists(tun))
                        foreach (var file in Directory.GetFiles(tun))
                            CopyIfChanged(file, Path.Combine(InstallFolder, "tun", Path.GetFileName(file)));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log($"copy to {InstallFolder} failed: {e}");
                return 10;
            }

            var xml = Path.Combine(Path.GetTempPath(), $"DualLink-task-{Environment.ProcessId}.xml");
            try
            {
                // schtasks reads UTF-16 task files reliably; UTF-8 ones fail on some Windows builds.
                File.WriteAllText(xml, TaskXml(InstalledExe, user), Encoding.Unicode);
                var (code, output) = RunSchtasks("/create", "/tn", TaskName, "/xml", xml, "/f");
                Log($"schtasks /create -> {code}: {output}");
                return code == 0 ? 0 : 11;
            }
            finally
            {
                try
                {
                    File.Delete(xml);
                }
                catch (IOException)
                {
                }
            }
        }

        int Uninstall()
        {
            if (TaskExists())
            {
                var (code, output) = RunSchtasks("/delete", "/tn", TaskName, "/f");
                Log($"schtasks /delete -> {code}: {output}");
                if (code != 0) return 11;
            }
            // Best effort: the copy can't be removed while it is the DualLink that is running.
            if (!SamePath(AppContext.BaseDirectory, InstallFolder) && Directory.Exists(InstallFolder))
            {
                try
                {
                    Directory.Delete(InstallFolder, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log($"could not remove {InstallFolder}: {e.Message}");
                }
            }
            return 0;
        }
    }

    private static bool TaskExists() => RunSchtasks("/query", "/tn", TaskName).Code == 0;

    private static (int Code, string Output) RunSchtasks(params string[] args)
    {
        var psi = new ProcessStartInfo(Schtasks)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, (stdout + stderr.Result).Trim());
    }

    private static string TaskXml(string exe, string user)
    {
        var u = SecurityElement.Escape(user);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Starts DualLink as administrator when you sign in, so the virtual NIC and Terminal (Admin) open without a UAC prompt.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{u}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{u}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(exe)}</Command>
                  <WorkingDirectory>{SecurityElement.Escape(Path.GetDirectoryName(exe))}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static string CurrentUser()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.Name;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);

    private static bool Differs(string a, string b)
    {
        var x = new FileInfo(a);
        var y = new FileInfo(b);
        return !y.Exists || x.Length != y.Length || x.LastWriteTimeUtc != y.LastWriteTimeUtc;
    }

    private static void CopyIfChanged(string source, string target)
    {
        if (!Differs(source, target)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".tmp";
        File.Copy(source, temp, overwrite: true);
        File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(source));
        File.Move(temp, target, overwrite: true);
    }
}

/// <summary>Opens Windows Terminal as administrator, like Start's right-click "Terminal (Admin)".</summary>
internal static class AdminTerminal
{
    public static void Open()
    {
        // When DualLink itself is elevated (started by the logon task), children inherit that: no UAC prompt.
        foreach (var exe in new[] { "wt.exe", "pwsh.exe", "powershell.exe" })
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            if (!Elevation.IsElevated) psi.Verb = "runas";
            try
            {
                Process.Start(psi);
                return;
            }
            catch (Win32Exception e) when (e.NativeErrorCode is 2 or 3) // not installed, try the next one
            {
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223) // UAC declined
            {
                return;
            }
        }
        throw new FileNotFoundException("Neither Windows Terminal nor PowerShell was found.");
    }
}
