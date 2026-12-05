using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DualLink.Core;

public sealed record AdapterInfo(string Id, string Name, string Description, NetworkInterfaceType Type,
    IPAddress Address, IPAddress? Gateway, int Index = -1, int PrefixLength = 0)
{
    public bool Contains(IPAddress target)
    {
        if (PrefixLength <= 0 || target.AddressFamily != Address.AddressFamily) return false;
        var a = Address.GetAddressBytes();
        var t = target.GetAddressBytes();
        var bits = Math.Min(PrefixLength, a.Length * 8);
        for (var i = 0; i < bits; i++)
        {
            var mask = 0x80 >> (i % 8);
            if ((a[i / 8] & mask) != (t[i / 8] & mask)) return false;
        }
        return true;
    }

    /// <summary>"10.168.99.0/24" style network of this adapter.</summary>
    public string Network
    {
        get
        {
            if (PrefixLength <= 0) return Address.ToString();
            var a = Address.GetAddressBytes();
            for (var i = 0; i < a.Length * 8; i++)
                if (i >= PrefixLength) a[i / 8] &= (byte)~(0x80 >> (i % 8));
            return $"{new IPAddress(a)}/{PrefixLength}";
        }
    }

    /// <summary>Host addresses of a small IPv4 subnet (/22 to /30), without this adapter's own address.</summary>
    public IEnumerable<IPAddress> SubnetHosts(int smallestPrefix = 22)
    {
        if (Address.AddressFamily != AddressFamily.InterNetwork || PrefixLength < smallestPrefix || PrefixLength > 30)
            yield break;
        var b = Address.GetAddressBytes();
        var self = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        var mask = uint.MaxValue << (32 - PrefixLength);
        var network = self & mask;
        var broadcast = network | ~mask;
        for (var h = network + 1; h < broadcast; h++)
            if (h != self)
                yield return new IPAddress([(byte)(h >> 24), (byte)(h >> 16), (byte)(h >> 8), (byte)h]);
    }

    public override string ToString() => $"{Name} - {Address}" + (Gateway != null ? $" via {Gateway}" : "");
}

public static class Adapters
{
    /// <summary>Up, non-loopback, non-tunnel adapters (the DualLink virtual NIC excluded) with an IPv4 address.</summary>
    public static List<AdapterInfo> List()
    {
        var result = new List<AdapterInfo>();
        foreach (var ni in SafeInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (VirtualNic.IsOurs(ni.Name, ni.Description)) continue;
            IPInterfaceProperties props;
            try
            {
                props = ni.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }
            var unicast = props.UnicastAddresses
                .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork
                                     && !IPAddress.IsLoopback(u.Address) && !IsLinkLocal(u.Address));
            if (unicast == null) continue;
            var address = unicast.Address;
            var prefix = 0;
            try
            {
                prefix = unicast.PrefixLength;
            }
            catch (PlatformNotSupportedException)
            {
            }
            var gateway = props.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            var index = -1;
            try
            {
                index = props.GetIPv4Properties()?.Index ?? -1;
            }
            catch (NetworkInformationException)
            {
            }
            catch (PlatformNotSupportedException)
            {
            }
            result.Add(new AdapterInfo(ni.Id, ni.Name, ni.Description, ni.NetworkInterfaceType, address, gateway, index, prefix));
        }
        return result;
    }

    /// <summary>
    /// Picks the adapter for the Direct link: has a gateway, and that gateway is not the phone
    /// (USB tether / phone hotspot). Wired first, then Wi-Fi.
    /// </summary>
    public static AdapterInfo? PickDirect(IReadOnlyList<AdapterInfo> adapters, string? preferredId, string? phoneHost,
        string? phoneAdapterId = null)
    {
        if (!string.IsNullOrEmpty(preferredId))
        {
            var chosen = adapters.FirstOrDefault(a => a.Id == preferredId);
            if (chosen != null) return chosen;
        }
        IPAddress.TryParse(phoneHost ?? "", out var phone);
        return adapters
            .Where(a => IsInternetCandidate(a) && (phone == null || a.Gateway == null || !a.Gateway.Equals(phone))
                        && (phone == null || !a.Contains(phone))
                        && (string.IsNullOrEmpty(phoneAdapterId) || a.Id != phoneAdapterId)
                        && !LooksLikePhone(a))
            .OrderBy(a => a.Type switch
            {
                // A PPPoE dial-up on the PC is the ISP connection itself.
                NetworkInterfaceType.Ppp => 0,
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => 1,
                NetworkInterfaceType.Wireless80211 => 2,
                _ => 3,
            })
            .FirstOrDefault();
    }

    /// <summary>
    /// Adapter that reaches the phone: the one picked in Settings, else the one whose network contains the
    /// phone's address (hotspot Wi-Fi or USB tether). Null = leave it to Windows routing.
    /// </summary>
    public static AdapterInfo? PickPhone(IReadOnlyList<AdapterInfo> adapters, string? phoneAdapterId, string? phoneHost)
    {
        if (!string.IsNullOrEmpty(phoneAdapterId))
        {
            var chosen = adapters.FirstOrDefault(a => a.Id == phoneAdapterId);
            if (chosen != null) return chosen;
        }
        if (!IPAddress.TryParse(phoneHost ?? "", out var phone)) return null;
        var onLink = OnLink(adapters, phone);
        return onLink != null && !onLink.Address.Equals(phone) ? onLink : null;
    }

    /// <summary>
    /// Why a typed phone address probably cannot work, or null if it looks fine. Catches the PC's own
    /// address typed instead of the phone's, and an address on none of the PC's networks.
    /// </summary>
    public static string? PhoneRouteNote(IReadOnlyList<AdapterInfo> adapters, string? phoneHost, string? phoneAdapterId)
    {
        if (!IPAddress.TryParse(phoneHost ?? "", out var phone)) return null;
        var own = adapters.FirstOrDefault(a => a.Address.Equals(phone));
        if (own != null)
            return $"{phone} is this PC's own address on {own.Name}" +
                   (own.Gateway != null ? $"; the phone is probably {own.Gateway}" : "");
        if (!string.IsNullOrEmpty(phoneAdapterId))
        {
            var chosen = adapters.FirstOrDefault(a => a.Id == phoneAdapterId);
            if (chosen == null) return "the adapter picked for the phone is not connected";
            if (chosen.PrefixLength > 0 && !chosen.Contains(phone))
                return $"{phone} is not on {chosen.Name}'s network {chosen.Network}" +
                       (chosen.Gateway != null ? $" (gateway {chosen.Gateway})" : "");
            return null;
        }
        if (!Balancer.IsPrivate(phone) || adapters.Any(a => a.Contains(phone))) return null;
        var nets = string.Join(", ", adapters.Where(a => a.PrefixLength > 0).Select(a => $"{a.Name} {a.Network}"));
        return $"{phone} is not on any of this PC's networks ({nets}). Join the phone's hotspot or plug in USB tethering";
    }

    public static AdapterInfo? OnLink(IEnumerable<AdapterInfo> adapters, IPAddress target) =>
        adapters.Where(a => a.Contains(target)).OrderByDescending(a => a.PrefixLength).FirstOrDefault();

    /// <summary>
    /// Has a default gateway, or is a PPP link (PPPoE broadband): point-to-point links have no gateway
    /// address but still carry the default route.
    /// </summary>
    public static bool IsInternetCandidate(AdapterInfo a) => a.Gateway != null || a.Type == NetworkInterfaceType.Ppp;

    public static string Describe(IEnumerable<AdapterInfo> adapters) => string.Join(Environment.NewLine,
        adapters.Select(a => $"{a.Name} | {a.Description} | {a.Type} | {a.Address} | gw {a.Gateway?.ToString() ?? "-"} | if {a.Index}"));

    /// <summary>Android USB tethering shows up as an RNDIS / NDIS device.</summary>
    public static bool LooksLikePhone(AdapterInfo a) =>
        a.Description.Contains("RNDIS", StringComparison.OrdinalIgnoreCase) ||
        a.Description.Contains("Remote NDIS", StringComparison.OrdinalIgnoreCase) ||
        a.Name.StartsWith("usb", StringComparison.OrdinalIgnoreCase);

    public static bool HasAddress(IPAddress address) =>
        SafeInterfaces().Any(ni => ni.OperationalStatus == OperationalStatus.Up && SafeAddresses(ni).Contains(address));

    private static IEnumerable<IPAddress> SafeAddresses(NetworkInterface ni)
    {
        try
        {
            return ni.GetIPProperties().UnicastAddresses.Select(u => u.Address).ToArray();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private static NetworkInterface[] SafeInterfaces()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private static bool IsLinkLocal(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }
}
