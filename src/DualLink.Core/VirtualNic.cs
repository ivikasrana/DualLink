using System.Net.NetworkInformation;

namespace DualLink.Core;

/// <summary>
/// Names and addresses shared by the tray app and its elevated helper for the "DualLink" virtual NIC:
/// a Wintun adapter run by tun2socks that feeds every app's traffic into the local proxy.
/// </summary>
public static class VirtualNic
{
    public const string AdapterName = "DualLink";
    public const string Address = "198.18.0.1";
    public const string Mask = "255.255.255.0";

    /// <summary>Two /1 routes beat the real 0.0.0.0/0 without touching it, and vanish with the adapter.</summary>
    public static readonly string[] Routes = ["0.0.0.0/1", "128.0.0.0/1"];

    public const string Tun2SocksExe = "tun2socks.exe";
    public const string WintunDll = "wintun.dll";

    public static string StopEventName(int ownerPid) => $@"Local\DualLink.VirtualNic.Stop.{ownerPid}";

    public static bool IsOurs(string name, string description) =>
        name.Equals(AdapterName, StringComparison.OrdinalIgnoreCase) ||
        description.Contains("tun2socks", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the virtual NIC exists and is up.</summary>
    public static bool IsUp()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(ni =>
                IsOurs(ni.Name, ni.Description) && ni.OperationalStatus == OperationalStatus.Up);
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    public static string Tun2SocksArguments(int proxyPort) =>
        $"--device tun://{AdapterName} --proxy socks5://127.0.0.1:{proxyPort} --loglevel warn --udp-timeout 60s";
}
