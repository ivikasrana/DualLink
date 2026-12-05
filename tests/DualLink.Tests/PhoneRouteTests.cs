using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using DualLink.Core;

namespace DualLink.Tests;

public class PhoneRouteTests
{
    private static readonly AdapterInfo Lan = new("lan", "vSwitch", "Hyper-V", NetworkInterfaceType.Ethernet,
        IPAddress.Parse("172.22.22.150"), IPAddress.Parse("172.22.22.22"), 13, 24);
    private static readonly AdapterInfo Wifi = new("wifi", "Wi-Fi", "Intel", NetworkInterfaceType.Wireless80211,
        IPAddress.Parse("10.168.99.40"), IPAddress.Parse("10.168.99.150"), 7, 24);
    private static readonly AdapterInfo Usb = new("usb", "Ethernet 3", "Remote NDIS based Internet Sharing Device",
        NetworkInterfaceType.Ethernet, IPAddress.Parse("192.168.42.20"), IPAddress.Parse("192.168.42.129"), 21, 24);

    [Fact]
    public void PhoneUsesTheAdapterOnItsNetwork()
    {
        Assert.Same(Wifi, Adapters.PickPhone([Lan, Wifi, Usb], "", "10.168.99.150"));
        Assert.Same(Usb, Adapters.PickPhone([Lan, Wifi, Usb], "", "192.168.42.129"));
        Assert.Null(Adapters.PickPhone([Lan, Wifi], "", "10.229.185.19"));
    }

    [Fact]
    public void PickedPhoneAdapterWins()
    {
        Assert.Same(Usb, Adapters.PickPhone([Lan, Wifi, Usb], "usb", "10.168.99.150"));
        // Not connected now: fall back to the network that holds the address.
        Assert.Same(Wifi, Adapters.PickPhone([Lan, Wifi], "usb", "10.168.99.150"));
    }

    [Fact]
    public void AutomaticLanSkipsThePhonesAdapter()
    {
        var wifiInternet = Wifi with { Gateway = IPAddress.Parse("10.168.99.1") };
        Assert.Same(Lan, Adapters.PickDirect([wifiInternet, Lan], null, "10.168.99.150"));
        Assert.Same(Lan, Adapters.PickDirect([Lan, Usb], null, "10.168.99.150", "usb"));
    }

    [Fact]
    public void RouteNotesExplainBadAddresses()
    {
        Assert.Contains("own address", Adapters.PhoneRouteNote([Lan, Wifi], "10.168.99.40", ""));
        Assert.Contains("10.168.99.150", Adapters.PhoneRouteNote([Lan, Wifi], "10.168.99.40", "")); // suggests gateway
        Assert.Contains("not on any", Adapters.PhoneRouteNote([Lan], "10.168.99.150", ""));
        Assert.Contains("not on Ethernet 3", Adapters.PhoneRouteNote([Lan, Wifi, Usb], "10.168.99.150", "usb"));
        Assert.Null(Adapters.PhoneRouteNote([Lan, Wifi], "10.168.99.150", ""));
        Assert.Null(Adapters.PhoneRouteNote([Lan, Wifi], "", ""));
    }

    [Fact]
    public void SubnetHostsSkipsOwnNetworkAndBroadcast()
    {
        var hosts = Wifi.SubnetHosts().Select(h => h.ToString()).ToList();
        Assert.Equal(253, hosts.Count);
        Assert.DoesNotContain("10.168.99.0", hosts);
        Assert.DoesNotContain("10.168.99.255", hosts);
        Assert.DoesNotContain("10.168.99.40", hosts);
        Assert.Contains("10.168.99.150", hosts);
        Assert.Empty((Wifi with { PrefixLength = 16 }).SubnetHosts());
        Assert.Equal("10.168.99.0/24", Wifi.Network);
    }

    [Fact]
    public async Task PrivateHostTimeoutsDoNotTakeTheLanDown()
    {
        // Bound to loopback, so every outside address fails at once (a soft failure, like a timeout).
        var lo = new AdapterInfo("lo", "lo", "loopback", NetworkInterfaceType.Loopback, IPAddress.Loopback, null);
        var direct = new DirectLink("direct", () => lo);
        var balancer = new Balancer([direct]);
        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAsync<LinkConnectException>(() => balancer.ConnectAsync("192.168.43.1", 8080, default));
        Assert.False(direct.IsDown);
        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<LinkConnectException>(() => balancer.ConnectAsync("8.8.8.8", 443, default));
        Assert.True(direct.IsDown);
    }

    [Fact]
    public async Task PinnedPhoneLinkConnectsThroughItsAdapter()
    {
        await using var origin = new FakeOrigin();
        await using var phoneServer = new FakePhoneSocks("k3y");
        var lo = new AdapterInfo("lo", "lo", "loopback", NetworkInterfaceType.Loopback, IPAddress.Loopback, null, -1, 8);
        var phone = new PhoneLink("phone") { Endpoint = new PhoneEndpoint("127.0.0.1", phoneServer.Port, "k3y"), Via = lo };
        Assert.True(await phone.ProbeAsync(default));
        Assert.Contains("via lo", phone.Status);
        using var socket = await phone.ConnectAsync("127.0.0.1", origin.Port, default);
        Assert.True(socket.Connected);
        Assert.Equal(IPAddress.Loopback, ((IPEndPoint)socket.LocalEndPoint!).Address);
    }

    [Fact]
    public async Task UnreachablePhoneShowsTheRouteNote()
    {
        var phone = new PhoneLink("phone") { Endpoint = new PhoneEndpoint("127.0.0.1", ClosedPort(), null), RouteNote = "join the hotspot" };
        Assert.False(await phone.ProbeAsync(default));
        Assert.Contains("join the hotspot", phone.Status);
    }

    [Fact]
    public async Task TesterReportsEachStep()
    {
        await using var phoneServer = new FakePhoneSocks("k3y");
        var lo = new AdapterInfo("lo", "lo", "loopback", NetworkInterfaceType.Loopback, IPAddress.Parse("127.0.0.5"), null, -1, 8);
        var wrongKey = await PhoneTester.RunAsync("127.0.0.1", phoneServer.Port, ClosedPort(), "nope", "", [lo]);
        Assert.False(wrongKey.Ok);
        Assert.Contains(wrongKey.Steps, s => s.Contains("through lo"));
        Assert.Contains(wrongKey.Steps, s => s.StartsWith("SOCKS port") && s.Contains("connected"));
        Assert.Contains(wrongKey.Steps, s => s.Contains("FAILED"));

        var closed = await PhoneTester.RunAsync("127.0.0.1", ClosedPort(), ClosedPort(), "", "", [lo]);
        Assert.False(closed.Ok);
        Assert.Contains(closed.Steps, s => s.Contains("cannot connect"));
    }

    [Fact]
    public async Task DiscoveryFindsInfoEndpointAndLogs()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await listener.AcceptTcpClientAsync();
                var s = c.GetStream();
                var buf = new byte[4096];
                _ = await s.ReadAsync(buf);
                var body = "{\"app\":\"proxyapp\",\"http\":" + port + ",\"socks\":1099,\"auth\":true,\"mode\":\"vpn\"}";
                await s.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            }
        });
        var lo = new AdapterInfo("lo", "lo", "loopback", NetworkInterfaceType.Loopback, IPAddress.Parse("127.0.0.5"), null, -1, 8);
        var log = new List<string>();
        var info = await PhoneDiscovery.FindAsync("127.0.0.1", port, log: log.Add, adapters: [lo]);
        Assert.NotNull(info);
        Assert.Equal(1099, info!.SocksPort);
        Assert.True(info.Auth);
        Assert.Contains(log, l => l.Contains("trying 127.0.0.1"));
    }

    private static int ClosedPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
