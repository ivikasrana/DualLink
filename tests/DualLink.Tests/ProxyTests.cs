using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using DualLink.Core;

namespace DualLink.Tests;

public class ProxyTests
{
    private static readonly AdapterInfo Loopback = new("lo", "lo", "loopback", NetworkInterfaceType.Ethernet,
        IPAddress.Loopback, null);

    private static (DirectLink, PhoneLink, Balancer) Links(int phonePort, string? key = null, int closedPhone = 0)
    {
        var direct = new DirectLink("direct", () => Loopback);
        var phone = new PhoneLink("phone")
        {
            Endpoint = new PhoneEndpoint("127.0.0.1", closedPhone != 0 ? closedPhone : phonePort, key),
        };
        return (direct, phone, new Balancer([direct, phone]));
    }

    private static HttpClient Client(string proxy) =>
        new(new SocketsHttpHandler { Proxy = new WebProxy(proxy), UseProxy = true, PooledConnectionLifetime = TimeSpan.Zero })
        {
            Timeout = TimeSpan.FromSeconds(10),
        };

    [Fact]
    public async Task HttpRequestsAreSpreadOverBothLinks()
    {
        await using var origin = new FakeOrigin();
        await using var phoneServer = new FakePhoneSocks();
        var (direct, phone, balancer) = Links(phoneServer.Port);
        await using var proxy = new LocalProxy(balancer, 0);
        proxy.Start();

        using var http = Client($"http://127.0.0.1:{proxy.Port}");
        var bodies = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ =>
            http.GetStringAsync($"http://127.0.0.1:{origin.Port}/file")));

        Assert.All(bodies, b => Assert.Equal(FakeOrigin.Body, b));
        Assert.True(direct.TotalConnections > 5, $"direct={direct.TotalConnections}");
        Assert.True(phone.TotalConnections > 5, $"phone={phone.TotalConnections}");
        Assert.Equal(40, direct.TotalConnections + phone.TotalConnections);
        Assert.True(direct.BytesDown > 0 && phone.BytesDown > 0);
    }

    [Theory]
    [InlineData("172.22.22.10", true)]
    [InlineData("192.168.43.1", true)]
    [InlineData("10.229.185.19", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("142.251.157.4", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("us.aws.cdn.hf.co", false)]
    public void PrivateAddressesAreDetected(string host, bool expected) =>
        Assert.Equal(expected, Balancer.IsPrivate(host));

    [Fact]
    public void PrivateTargetsUseTheAdapterWhoseSubnetHasThem()
    {
        var lan = new AdapterInfo("lan", "vSwitch", "lan", NetworkInterfaceType.Ethernet,
            IPAddress.Parse("172.22.22.150"), IPAddress.Parse("172.22.22.22"), 13, 24);
        var wifi = new AdapterInfo("wifi", "Wi-Fi", "wifi", NetworkInterfaceType.Wireless80211,
            IPAddress.Parse("10.229.185.130"), IPAddress.Parse("10.229.185.19"), 7, 24);
        var direct = new DirectLink("direct", () => lan, lanAdapters: () => [lan, wifi]);
        Assert.Same(wifi, direct.AdapterFor(lan, IPAddress.Parse("10.229.185.19")));
        Assert.Same(lan, direct.AdapterFor(lan, IPAddress.Parse("172.22.22.10")));
        Assert.Same(lan, direct.AdapterFor(lan, IPAddress.Parse("192.168.43.1")));
        Assert.Same(lan, direct.AdapterFor(lan, IPAddress.Parse("142.251.157.4")));
    }

    [Fact]
    public async Task PrivateDestinationsNeverUseThePhone()
    {
        await using var phoneServer = new FakePhoneSocks();
        var (_, phone, balancer) = Links(phoneServer.Port);
        balancer.Mode = BalanceMode.PhoneOnly;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<Exception>(() => balancer.ConnectAsync("192.168.255.254", 9, cts.Token));
        Assert.Equal(0, phone.TotalConnections);
        Assert.Equal(0, phoneServer.Connections);
        Assert.Null(phone.LastError);
    }

    [Fact]
    public async Task ConnectTunnelWorksAndSendsHostnameToPhone()
    {
        await using var origin = new FakeOrigin();
        await using var phoneServer = new FakePhoneSocks();
        var (_, _, balancer) = Links(phoneServer.Port);
        balancer.Mode = BalanceMode.PhoneOnly;
        await using var proxy = new LocalProxy(balancer, 0);
        proxy.Start();

        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = new NetworkStream(socket);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT origin.test:{origin.Port} HTTP/1.1\r\nHost: origin.test\r\n\r\n"));
        var reader = new StreamReader(stream, Encoding.ASCII);
        Assert.StartsWith("HTTP/1.1 200", await reader.ReadLineAsync());
        Assert.Equal("", await reader.ReadLineAsync());
        // Now talking to the origin through the tunnel.
        await stream.WriteAsync("GET / HTTP/1.1\r\nHost: origin.test\r\n\r\n"u8.ToArray());
        var rest = await reader.ReadToEndAsync();
        Assert.Contains(FakeOrigin.Body, rest);
        Assert.Contains($"origin.test:{origin.Port}", phoneServer.Targets);
    }

    [Fact]
    public async Task Socks5InboundWorks()
    {
        await using var origin = new FakeOrigin();
        await using var phoneServer = new FakePhoneSocks();
        var (_, _, balancer) = Links(phoneServer.Port);
        await using var proxy = new LocalProxy(balancer, 0);
        proxy.Start();

        using var http = Client($"socks5://127.0.0.1:{proxy.Port}");
        for (var i = 0; i < 6; i++)
            Assert.Equal(FakeOrigin.Body, await http.GetStringAsync($"http://127.0.0.1:{origin.Port}/"));
    }

    [Fact]
    public async Task PairingKeyIsSentToPhone()
    {
        await using var origin = new FakeOrigin();
        await using var phoneServer = new FakePhoneSocks(key: "abc23xyz");
        var (_, phone, balancer) = Links(phoneServer.Port, key: "abc23xyz");
        balancer.Mode = BalanceMode.PhoneOnly;
        await using var proxy = new LocalProxy(balancer, 0);
        proxy.Start();

        using var http = Client($"http://127.0.0.1:{proxy.Port}");
        Assert.Equal(FakeOrigin.Body, await http.GetStringAsync($"http://127.0.0.1:{origin.Port}/"));
        Assert.Equal(1, phoneServer.Connections);
        Assert.Null(phone.LastError);
    }

    [Fact]
    public async Task WrongKeyTakesPhoneDownAndFallsBackToDirect()
    {
        await using var origin = new FakeOrigin();
        await using var phoneServer = new FakePhoneSocks(key: "right");
        var (direct, phone, balancer) = Links(phoneServer.Port, key: "wrong");
        await using var proxy = new LocalProxy(balancer, 0);
        proxy.Start();

        using var http = Client($"http://127.0.0.1:{proxy.Port}");
        for (var i = 0; i < 10; i++)
            Assert.Equal(FakeOrigin.Body, await http.GetStringAsync($"http://127.0.0.1:{origin.Port}/"));
        Assert.True(phone.IsDown);
        Assert.Contains("key", phone.LastError);
        Assert.True(direct.TotalConnections >= 9);
    }

    [Fact]
    public async Task UnreachablePhoneFailsOverWithoutErrors()
    {
        await using var origin = new FakeOrigin();
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();

        var (direct, phone, balancer) = Links(0, closedPhone: closedPort);
        await using var proxy = new LocalProxy(balancer, 0);
        proxy.Start();

        using var http = Client($"http://127.0.0.1:{proxy.Port}");
        var bodies = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            http.GetStringAsync($"http://127.0.0.1:{origin.Port}/")));
        Assert.All(bodies, b => Assert.Equal(FakeOrigin.Body, b));
        Assert.True(phone.IsDown);
        // Relays close just after the response reaches the client.
        for (var i = 0; i < 50 && (phone.Active != 0 || direct.Active != 0); i++) await Task.Delay(20);
        Assert.Equal(0, phone.Active);
        Assert.Equal(0, direct.Active);
    }

    [Fact]
    public async Task WeightsShiftTheSplit()
    {
        await using var origin = new FakeOrigin();
        await using var phoneServer = new FakePhoneSocks();
        var (direct, phone, balancer) = Links(phoneServer.Port);
        direct.Weight = 3;
        phone.Weight = 1;
        // Hold connections open so least-connections sees concurrency.
        var sockets = new List<Socket>();
        for (var i = 0; i < 40; i++)
        {
            var (s, lease) = await balancer.ConnectAsync("127.0.0.1", origin.Port, CancellationToken.None);
            sockets.Add(s);
            _ = lease; // keep lease active
        }
        Assert.Equal(30, direct.Active);
        Assert.Equal(10, phone.Active);
        sockets.ForEach(s => s.Dispose());
    }

    [Fact]
    public void ParsesProxyAppPairLink()
    {
        var pair = PairLink.Parse("proxyapp://pair?h=192.168.42.129&p=8080&s=1080&m=proxy&k=ab%2Bcd");
        Assert.NotNull(pair);
        Assert.Equal("192.168.42.129", pair.Host);
        Assert.Equal(1080, pair.SocksPort);
        Assert.Equal("ab+cd", pair.Key);
        Assert.Null(PairLink.Parse("http://x"));
        Assert.Null(PairLink.Parse("proxyapp://pair?h=x&p=0&s=1080"));
    }

    [Theory]
    [InlineData("example.com:443", "example.com", 443)]
    [InlineData("[::1]:8443", "::1", 8443)]
    [InlineData("example.com", "example.com", 443)]
    public void ParsesHostPort(string text, string host, int port)
    {
        Assert.True(HostPort.TryParse(text, 443, out var h, out var p));
        Assert.Equal(host, h);
        Assert.Equal(port, p);
    }

    [Fact]
    public void DirectAdapterSkipsThePhoneTether()
    {
        var lan = new AdapterInfo("1", "Ethernet", "Realtek", NetworkInterfaceType.Ethernet,
            IPAddress.Parse("192.168.0.10"), IPAddress.Parse("192.168.0.1"));
        var usb = new AdapterInfo("2", "Ethernet 2", "Remote NDIS based Internet Sharing Device",
            NetworkInterfaceType.Ethernet, IPAddress.Parse("192.168.42.10"), IPAddress.Parse("192.168.42.129"));
        var hotspot = new AdapterInfo("3", "Wi-Fi", "Intel Wi-Fi", NetworkInterfaceType.Wireless80211,
            IPAddress.Parse("10.10.10.5"), IPAddress.Parse("10.10.10.1"));

        Assert.Equal(lan, Adapters.PickDirect([usb, lan], null, "192.168.42.129"));
        // PC on the phone's Wi-Fi hotspot and LAN cable: Wi-Fi gateway is the phone.
        Assert.Equal(lan, Adapters.PickDirect([hotspot, lan], null, "10.10.10.1"));
        // Phone on the same router as the PC: the LAN adapter is still fine for Direct.
        Assert.Equal(lan, Adapters.PickDirect([lan], null, "192.168.0.50"));
        Assert.Equal(hotspot, Adapters.PickDirect([hotspot, lan], "3", null));
    }
}

public class SpeedTestTests
{
    [Fact]
    public void SuggestsWeightsFromSoloSpeeds()
    {
        var lan = new DirectLink("Direct (LAN)", () => null, requireAdapter: false);
        var phone = new PhoneLink("Phone") { Endpoint = new PhoneEndpoint("10.0.0.1", 1080, null) };
        var mb = 1048576.0;
        var phases = new List<SpeedPhase>
        {
            new("Direct (LAN) alone", new Dictionary<string, double> { ["Direct (LAN)"] = 25.4 * mb }, null),
            new("Phone alone", new Dictionary<string, double> { ["Phone"] = 6.6 * mb }, null),
        };
        var weights = SpeedTest.Suggest(phases, [lan, phone]);
        Assert.Equal(4.0, weights["Direct (LAN)"]);
        Assert.Equal(1.0, weights["Phone"]);
    }
}
