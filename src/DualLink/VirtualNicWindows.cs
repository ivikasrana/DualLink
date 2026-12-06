using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DualLink.Core;

namespace DualLink;

/// <summary>
/// Tray side of the virtual NIC. Creating a network adapter and changing routes needs admin rights, so
/// DualLink starts a copy of itself elevated (one UAC prompt) with <c>--virtual-nic</c>; that helper runs
/// tun2socks and owns the routes. Stopping = signalling a named event; the helper also stops when this
/// process dies, so a crash cannot leave the PC routed into a dead proxy.
/// </summary>
internal sealed class VirtualNicController : IDisposable
{
    private readonly EventWaitHandle stopEvent;
    private Process? helper;

    public VirtualNicController()
    {
        stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset,
            VirtualNic.StopEventName(Environment.ProcessId));
    }

    public static string ToolsFolder => Path.Combine(AppContext.BaseDirectory, "tun");

    /// <summary>
    /// The elevated helper runs from a local copy: an elevated process does not see the drive letters of the
    /// normal session (mapped network drives, subst), so starting dist\DualLink.exe from such a drive fails with
    /// "path not found". %LocalAppData% is always on a drive both sessions see.
    /// </summary>
    public static string HelperFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DualLink", "nic");

    /// <summary>The helper's own log (it writes next to its exe, i.e. in <see cref="HelperFolder"/>).</summary>
    public static string HelperLog => Path.Combine(HelperFolder, "logs", "duallink.log");

    private long helperLogStart;
    private string? helperLog;

    public bool Running => helper is { HasExited: false };

    public event Action<string>? Log;

    /// <summary>Raised (on a worker thread) when the helper exits without being asked to.</summary>
    public event Action<int>? Exited;

    /// <summary>Returns null on success, otherwise a message for the user.</summary>
    public string? Start(int proxyPort)
    {
        if (Running) return null;
        var missing = new[] { VirtualNic.Tun2SocksExe, VirtualNic.WintunDll }
            .Where(f => !File.Exists(Path.Combine(ToolsFolder, f))).ToArray();
        if (missing.Length > 0)
            return $"Missing {string.Join(" and ", missing)} in {ToolsFolder}. Rebuild with build.ps1 (it downloads them).";
        if (Environment.ProcessPath is not { } exe) return "Cannot find DualLink.exe";

        string helperExe;
        if (Elevation.IsElevated)
        {
            // Already admin (started by the logon task): run the helper from this exe. Starting the user-writable
            // %LocalAppData% copy from an elevated process would hand admin rights, without a prompt, to whatever
            // replaced that file. The helper then logs into our own log file, so there is nothing to forward.
            helperExe = exe;
            helperLog = null;
        }
        else
        {
            try
            {
                helperExe = PrepareHelperCopy(exe);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log?.Invoke($"Copying the helper to {HelperFolder} failed: {e}");
                return $"Could not copy the helper to {HelperFolder}: {e.Message}";
            }
            helperLog = HelperLog;
        }

        stopEvent.Reset();
        helperLogStart = helperLog != null && File.Exists(helperLog) ? new FileInfo(helperLog).Length : 0;
        var psi = new ProcessStartInfo(helperExe)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(helperExe)!,
            Arguments = $"--virtual-nic {Environment.ProcessId} {proxyPort}",
        };
        try
        {
            var p = Process.Start(psi);
            if (p == null) return "Could not start the virtual NIC helper";
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) =>
            {
                var code = SafeExitCode(p);
                ForwardHelperLog();
                Log?.Invoke($"Virtual NIC helper exited ({code})");
                if (!stopEvent.WaitOne(0)) Exited?.Invoke(code);
            };
            helper = p;
            Log?.Invoke($"Virtual NIC helper started from {helperExe}");
            return null;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return "Administrator permission was declined; the virtual NIC needs it to create the adapter.";
        }
        catch (Win32Exception e)
        {
            Log?.Invoke($"Starting {helperExe} elevated failed: {e.NativeErrorCode} {e.Message}");
            return $"Could not start the helper ({e.NativeErrorCode}): {e.Message}";
        }
    }

    /// <summary>Copies DualLink.exe and tun\* (those present) to <see cref="HelperFolder"/> when they changed.</summary>
    internal static string PrepareHelperCopy(string exe)
    {
        var target = Path.Combine(HelperFolder, "DualLink.exe");
        CopyIfChanged(exe, target);
        foreach (var file in new[] { VirtualNic.Tun2SocksExe, VirtualNic.WintunDll })
            if (File.Exists(Path.Combine(ToolsFolder, file)))
                CopyIfChanged(Path.Combine(ToolsFolder, file), Path.Combine(HelperFolder, "tun", file));
        return target;
    }

    private static void CopyIfChanged(string source, string target)
    {
        var from = new FileInfo(source);
        var to = new FileInfo(target);
        if (to.Exists && to.Length == from.Length && to.LastWriteTimeUtc == from.LastWriteTimeUtc) return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".tmp";
        File.Copy(source, temp, overwrite: true);
        File.SetLastWriteTimeUtc(temp, from.LastWriteTimeUtc);
        File.Move(temp, target, overwrite: true);
    }

    /// <summary>Copies what the helper logged during this run into the main log.</summary>
    private void ForwardHelperLog()
    {
        try
        {
            if (helperLog == null || !File.Exists(helperLog)) return;
            using var stream = new FileStream(helperLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < helperLogStart) helperLogStart = 0; // rotated
            stream.Seek(helperLogStart, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
                if (line.Length > 0) Log?.Invoke($"(helper) {line}");
        }
        catch (IOException)
        {
        }
    }

    public void Stop()
    {
        stopEvent.Set();
        var p = helper;
        helper = null;
        if (p == null) return;
        try
        {
            if (!p.WaitForExit(TimeSpan.FromSeconds(8)))
                Log?.Invoke("Virtual NIC helper did not stop in time");
        }
        catch (InvalidOperationException)
        {
        }
        p.Dispose();
    }

    private static int SafeExitCode(Process p)
    {
        try
        {
            return p.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }

    public void Dispose()
    {
        Stop();
        stopEvent.Dispose();
    }
}

/// <summary>
/// The elevated helper (<c>DualLink.exe --virtual-nic &lt;ownerPid&gt; &lt;port&gt;</c>). Exit codes:
/// 0 stopped normally, 2 bad arguments, 3 tools missing, 4 adapter never appeared, 5 tun2socks died.
/// </summary>
internal static class VirtualNicHelper
{
    private static readonly TimeSpan AdapterTimeout = TimeSpan.FromSeconds(20);

    public static int Run(string[] args)
    {
        if (args.Length < 3 || !int.TryParse(args[1], out var ownerPid) || !int.TryParse(args[2], out var port))
            return 2;
        void Log(string m) => FileLog.Write($"[nic] {m}");

        var tun2socks = Path.Combine(VirtualNicController.ToolsFolder, VirtualNic.Tun2SocksExe);
        if (!File.Exists(tun2socks) || !File.Exists(Path.Combine(VirtualNicController.ToolsFolder, VirtualNic.WintunDll)))
        {
            Log($"tools missing in {VirtualNicController.ToolsFolder}");
            return 3;
        }

        Process owner;
        EventWaitHandle stop;
        try
        {
            owner = Process.GetProcessById(ownerPid);
            stop = EventWaitHandle.OpenExisting(VirtualNic.StopEventName(ownerPid));
        }
        catch (Exception e) when (e is ArgumentException or WaitHandleCannotBeOpenedException
                                      or UnauthorizedAccessException)
        {
            Log($"owner {ownerPid} gone: {e.Message}");
            return 2;
        }

        // Kill-on-close job: if this helper dies for any reason, Windows kills tun2socks, the adapter
        // disappears and its routes with it.
        using var job = new KillOnCloseJob();
        RemoveRoutes(Log); // leftovers from a previous run, if any

        // Only IPv4 goes through the virtual NIC, so IPv6 is switched off on the real adapters while it
        // runs; otherwise IPv6-capable sites would bypass the balancer.
        Ipv6Switch.Disable(Log);
        try
        {
            return RunTunnel(tun2socks, port, job, owner, stop, Log);
        }
        finally
        {
            Ipv6Switch.Restore(Log);
        }
    }

    private static int RunTunnel(string tun2socks, int port, KillOnCloseJob job, Process owner, EventWaitHandle stop,
        Action<string> Log)
    {
        var psi = new ProcessStartInfo(tun2socks, VirtualNic.Tun2SocksArguments(port))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = VirtualNicController.ToolsFolder,
        };
        using var tun = Process.Start(psi);
        if (tun == null)
        {
            Log("tun2socks did not start");
            return 5;
        }
        job.Add(tun);
        tun.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log($"tun2socks: {e.Data}"); };
        tun.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log($"tun2socks: {e.Data}"); };
        tun.BeginOutputReadLine();
        tun.BeginErrorReadLine();
        Log($"tun2socks started (pid {tun.Id}) -> socks5://127.0.0.1:{port}");

        try
        {
            var watch = Stopwatch.StartNew();
            while (!VirtualNic.IsUp())
            {
                if (tun.HasExited)
                {
                    Log($"tun2socks exited early ({tun.ExitCode})");
                    return 5;
                }
                if (watch.Elapsed > AdapterTimeout || stop.WaitOne(250))
                {
                    Log("adapter did not come up");
                    return 4;
                }
            }

            Netsh(Log, $"interface ipv4 set address name=\"{VirtualNic.AdapterName}\" source=static " +
                       $"address={VirtualNic.Address} mask={VirtualNic.Mask} gateway=none");
            Netsh(Log, $"interface ipv4 set interface interface=\"{VirtualNic.AdapterName}\" metric=1");
            foreach (var route in VirtualNic.Routes)
                Netsh(Log, $"interface ipv4 add route prefix={route} interface=\"{VirtualNic.AdapterName}\" " +
                           "nexthop=0.0.0.0 metric=1 store=active");
            Log("routes installed; all IPv4 traffic now goes through DualLink");

            using var ownerExit = new ProcessWaitHandle(owner);
            using var tunExit = new ProcessWaitHandle(tun);
            var which = WaitHandle.WaitAny([stop, ownerExit, tunExit]);
            Log(which switch
            {
                0 => "stop requested",
                1 => "DualLink exited; removing the virtual NIC",
                _ => $"tun2socks exited ({tun.ExitCode})",
            });
            return which == 2 ? 5 : 0;
        }
        finally
        {
            RemoveRoutes(Log);
            if (!tun.HasExited)
            {
                try
                {
                    tun.Kill();
                    tun.WaitForExit(5000);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                {
                }
            }
            Log("virtual NIC removed");
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(Process p) =>
            SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(p.Handle, ownsHandle: false);
    }

    private static void RemoveRoutes(Action<string> log)
    {
        foreach (var route in VirtualNic.Routes)
            Netsh(log, $"interface ipv4 delete route prefix={route} interface=\"{VirtualNic.AdapterName}\" store=active",
                quiet: true);
    }

    private static void Netsh(Action<string> log, string arguments, bool quiet = false)
    {
        var psi = new ProcessStartInfo("netsh.exe", arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        try
        {
            using var p = Process.Start(psi)!;
            var output = (p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()).Trim();
            p.WaitForExit();
            if (p.ExitCode != 0 && !quiet) log($"netsh {arguments} -> {p.ExitCode}: {output}");
        }
        catch (Win32Exception e)
        {
            if (!quiet) log($"netsh failed: {e.Message}");
        }
    }
}

/// <summary>
/// Turns the IPv6 binding (ms_tcpip6) off on every adapter that has it and back on afterwards. The adapters
/// it changed are saved in ipv6-disabled.txt, so if a run crashes before restoring, the next run (or stop)
/// still turns them back on.
/// </summary>
internal static class Ipv6Switch
{
    private static string StateFile => Path.Combine(AppContext.BaseDirectory, "ipv6-disabled.txt");

    public static void Disable(Action<string> log)
    {
        var enabled = PowerShell(log,
            "Get-NetAdapterBinding -ComponentID ms_tcpip6 | Where-Object Enabled | ForEach-Object { $_.Name }")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(n => !VirtualNic.IsOurs(n, ""))
            .ToList();
        var names = Saved().Union(enabled, StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0) return;
        File.WriteAllLines(StateFile, names); // before changing anything, so a crash can be undone
        if (enabled.Count == 0) return;
        PowerShell(log, $"Disable-NetAdapterBinding -Name {List(enabled)} -ComponentID ms_tcpip6 -Confirm:$false");
        log($"IPv6 disabled on: {string.Join(", ", enabled)}");
    }

    public static void Restore(Action<string> log)
    {
        var names = Saved();
        if (names.Count == 0) return;
        PowerShell(log, $"Enable-NetAdapterBinding -Name {List(names)} -ComponentID ms_tcpip6 -ErrorAction SilentlyContinue");
        log($"IPv6 re-enabled on: {string.Join(", ", names)}");
        try
        {
            File.Delete(StateFile);
        }
        catch (IOException)
        {
        }
    }

    private static List<string> Saved()
    {
        try
        {
            return File.Exists(StateFile)
                ? File.ReadAllLines(StateFile).Where(l => l.Trim().Length > 0).Select(l => l.Trim()).ToList()
                : [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    /// <summary>PowerShell array literal of single-quoted names.</summary>
    internal static string List(IEnumerable<string> names) =>
        "@(" + string.Join(",", names.Select(n => "'" + n.Replace("'", "''") + "'")) + ")";

    private static string PowerShell(Action<string> log, string command)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command })
            psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            var errors = p.StandardError.ReadToEndAsync();
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (errors.Result.Trim() is { Length: > 0 } e) log($"powershell: {e}");
            return output;
        }
        catch (Win32Exception e)
        {
            log($"powershell failed: {e.Message}");
            return "";
        }
    }
}

/// <summary>Windows job object that kills its processes when the last handle (this process) closes.</summary>
internal sealed class KillOnCloseJob : IDisposable
{
    private readonly IntPtr handle;

    public KillOnCloseJob()
    {
        handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) return;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = { LimitFlags = 0x2000 /* JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE */ },
        };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            SetInformationJobObject(handle, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)size);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public void Add(Process process)
    {
        if (handle != IntPtr.Zero) AssignProcessToJobObject(handle, process.Handle);
    }

    public void Dispose()
    {
        if (handle != IntPtr.Zero) CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
