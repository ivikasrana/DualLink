using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using DualLink.Core;
using Microsoft.Win32;

namespace DualLink;

internal static class Paths
{
    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DualLink");

    public static string Settings => Path.Combine(Folder, "settings.json");
    public static string ProxyBackup => Path.Combine(Folder, "system-proxy-backup.json");

    /// <summary>Copy of the settings taken the last time every link was carrying traffic.</summary>
    public static string LastWorking => Path.Combine(Folder, "last-working-settings.json");
}

/// <summary>Points the Windows (WinINet) proxy at DualLink and restores the previous setting.</summary>
internal static class SystemProxy
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    private sealed record Backup(int Enable, string? Server, string? Override);

    private static readonly string OverrideList = string.Join(";",
        new[] { "localhost", "127.*", "10.*", "192.168.*", "169.254.*" }
            .Concat(Enumerable.Range(16, 16).Select(n => $"172.{n}.*"))
            .Append("<local>"));

    public static void Enable(int port)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        var ours = Server(port);
        if (!IsOurs(key, port))
        {
            var backup = new Backup(key.GetValue("ProxyEnable") as int? ?? 0,
                key.GetValue("ProxyServer") as string, key.GetValue("ProxyOverride") as string);
            Directory.CreateDirectory(Paths.Folder);
            File.WriteAllText(Paths.ProxyBackup, JsonSerializer.Serialize(backup));
        }
        key.SetValue("ProxyServer", ours);
        key.SetValue("ProxyOverride", OverrideList);
        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        Refresh();
    }

    /// <summary>Restores the saved setting if the registry still points at DualLink (any port).</summary>
    public static void Disable()
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        var server = key.GetValue("ProxyServer") as string ?? "";
        if (!server.StartsWith("127.0.0.1:", StringComparison.Ordinal)) return;

        Backup? backup = null;
        try
        {
            if (File.Exists(Paths.ProxyBackup))
                backup = JsonSerializer.Deserialize<Backup>(File.ReadAllText(Paths.ProxyBackup));
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
        }
        key.SetValue("ProxyEnable", backup?.Enable ?? 0, RegistryValueKind.DWord);
        SetOrDelete(key, "ProxyServer", backup?.Server);
        SetOrDelete(key, "ProxyOverride", backup?.Override);
        Refresh();
        try
        {
            File.Delete(Paths.ProxyBackup);
        }
        catch (IOException)
        {
        }
    }

    private static string Server(int port) => $"127.0.0.1:{port}";

    private static bool IsOurs(RegistryKey key, int port) =>
        key.GetValue("ProxyEnable") as int? == 1 && key.GetValue("ProxyServer") as string == Server(port);

    private static void SetOrDelete(RegistryKey key, string name, string? value)
    {
        if (value == null) key.DeleteValue(name, throwOnMissingValue: false);
        else key.SetValue(name, value);
    }

    private static void Refresh()
    {
        InternetSetOption(IntPtr.Zero, 39 /* SETTINGS_CHANGED */, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, 37 /* REFRESH */, IntPtr.Zero, 0);
    }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int option, IntPtr buffer, int length);
}

internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "DualLink";

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && Environment.ProcessPath is { } exe) key.SetValue(Name, $"\"{exe}\"");
        else key.DeleteValue(Name, throwOnMissingValue: false);
    }
}

internal static class ProxyTerminal
{
    /// <summary>Opens PowerShell with the proxy variables set; any CLI tool started from it is balanced.</summary>
    public static void OpenPowerShell(int port)
    {
        var shell = FindOnPath("pwsh.exe") ?? "powershell.exe";
        var banner = $"DualLink: HTTP_PROXY / HTTPS_PROXY / ALL_PROXY = {ProxyEnvironment.Url(port)}. " +
                     "Tools started here (curl, git, wget, pip, npm, aria2c...) are load balanced.";
        var psi = Start(shell);
        psi.ArgumentList.Add("-NoExit");
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add($"$Host.UI.RawUI.WindowTitle='DualLink proxy'; Write-Host '{banner}' -ForegroundColor Green");
        Launch(psi, port);
    }

    public static void OpenCmd(int port)
    {
        var psi = Start("cmd.exe");
        psi.ArgumentList.Add("/k");
        psi.ArgumentList.Add($"title DualLink proxy && echo DualLink: HTTP_PROXY / HTTPS_PROXY / ALL_PROXY = {ProxyEnvironment.Url(port)}");
        Launch(psi, port);
    }

    private static ProcessStartInfo Start(string exe) => new(exe)
    {
        UseShellExecute = false,
        WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    };

    private static void Launch(ProcessStartInfo psi, int port)
    {
        foreach (var (name, value) in ProxyEnvironment.Variables(port)) psi.Environment[name] = value;
        Process.Start(psi);
    }

    private static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(dir => Path.Combine(dir.Trim(), exe))
        .FirstOrDefault(File.Exists);
}

internal static class Format
{
    public static string Rate(double bytesPerSecond) => Bytes(bytesPerSecond) + "/s";

    public static string Bytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (bytes >= 1024 && i < units.Length - 1)
        {
            bytes /= 1024;
            i++;
        }
        return i == 0 ? $"{bytes:0} {units[i]}" : $"{bytes:0.0} {units[i]}";
    }
}
