using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using DualLink.Core;

namespace DualLink.Tests;

/// <summary>SOCKS5 UDP ASSOCIATE, which the virtual NIC (tun2socks) uses for DNS and other UDP.</summary>
public class UdpTests
{
    private static readonly AdapterInfo Loopback = new("lo", "lo", "loopback", NetworkInterfaceType.Ethernet,
        IPAddress.Loopback, null);

    private static async Task<(Socket Control, IPEndPoint Relay)> AssociateAsync(int proxyPort)
    {
        var control = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await control.ConnectAsync(IPAddress.Loopback, proxyPort);
        await control.SendAsync(new byte[] { 5, 1, 0 });
        var greet = new byte[2];
        await ReceiveExactAsync(control, greet);
        Assert.Equal(new byte[] { 5, 0 }, greet);
        await control.SendAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 });
        var reply = new byte[10];
        await ReceiveExactAsync(control, reply);
        Assert.Equal(0, reply[1]);
        Assert.Equal(1, reply[3]);
        var relay = new IPEndPoint(new IPAddress(reply.AsSpan(4, 4)), (reply[8] << 8) | reply[9]);
        return (control, relay);
    }

    private static async Task ReceiveExactAsync(Socket s, byte[] buffer)
    {
        var read = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (read < buffer.Length)
        {
            var n = await s.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, timeout.Token);
            Assert.NotEqual(0, n);
            read += n;
        }
    }

    private static byte[] Packet(byte[] address, byte atyp, int port, string text)
    {
        var data = Encoding.ASCII.GetBytes(text);
        return [0, 0, 0, atyp, .. address, (byte)(port >> 8), (byte)port, .. data];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UdpIsRelayedThroughTheLanLink(bool useHostname)
    {
        using var echo = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        echo.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var echoPort = ((IPEndPoint)echo.LocalEndPoint!).Port;
        _ = Task.Run(async () =>
        {
            var buf = new byte[2048];
            while (true)
            {
                var r = await echo.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
                var answer = Encoding.ASCII.GetBytes("echo:" + Encoding.ASCII.GetString(buf, 0, r.ReceivedBytes));
                await echo.SendToAsync(answer, SocketFlags.None, r.RemoteEndPoint);
            }
        });

        var direct = new DirectLink("direct", () => Loopback);
        var phone = new PhoneLink("phone");
        await using var proxy = new LocalProxy(new Balancer([direct, phone]), 0);
        proxy.Start();

        var (control, relay) = await AssociateAsync(proxy.Port);
        using var controlSocket = control;
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        client.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var packet = useHostname
            ? Packet([9, .. "localhost"u8.ToArray()], 3, echoPort, "ping")
            : Packet([127, 0, 0, 1], 1, echoPort, "ping");
        await client.SendToAsync(packet, SocketFlags.None, relay);

        var buffer = new byte[2048];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var r = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
        Assert.True(LocalProxy.TryParseUdpHeader(buffer.AsSpan(0, r.ReceivedBytes), out var host, out var port, out var offset));
        Assert.Equal("127.0.0.1", host);
        Assert.Equal(echoPort, port);
        Assert.Equal("echo:ping", Encoding.ASCII.GetString(buffer, offset, r.ReceivedBytes - offset));
        for (var i = 0; i < 50 && (direct.BytesUp != 4 || direct.BytesDown != 9); i++) await Task.Delay(20);
        Assert.Equal(4, direct.BytesUp);
        Assert.Equal(9, direct.BytesDown);
    }

    [Fact]
    public async Task AssociationEndsWithTheControlConnection()
    {
        var direct = new DirectLink("direct", () => Loopback);
        await using var proxy = new LocalProxy(new Balancer([direct]), 0);
        proxy.Start();
        var (control, _) = await AssociateAsync(proxy.Port);
        control.Dispose();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (proxy.ClientCount > 0 && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal(0, proxy.ClientCount);
    }

    [Fact]
    public void UdpHeaderParsing()
    {
        Assert.True(LocalProxy.TryParseUdpHeader([0, 0, 0, 1, 8, 8, 8, 8, 0, 53, 0xAA], out var h, out var p, out var o));
        Assert.Equal(("8.8.8.8", 53, 10), (h, p, o));
        Assert.False(LocalProxy.TryParseUdpHeader([0, 0, 1, 1, 8, 8, 8, 8, 0, 53], out _, out _, out _)); // fragment
        Assert.False(LocalProxy.TryParseUdpHeader([0, 0, 0, 1, 8, 8], out _, out _, out _)); // truncated
        Assert.False(LocalProxy.TryParseUdpHeader([0, 0, 0, 3, 5, 65], out _, out _, out _)); // truncated name
    }

    [Fact]
    public void VirtualNicAdapterIsNeverPickedForTheLanLink()
    {
        Assert.True(VirtualNic.IsOurs("DualLink", "tun2socks Tunnel"));
        Assert.True(VirtualNic.IsOurs("Ethernet 7", "tun2socks Tunnel"));
        Assert.False(VirtualNic.IsOurs("vSwitch", "Hyper-V Virtual Ethernet Adapter"));
        Assert.Contains("--proxy socks5://127.0.0.1:7890", VirtualNic.Tun2SocksArguments(7890));
    }
}
