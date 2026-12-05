using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using DualLink.Core;

namespace DualLink.Tests;

public class RebalanceTests
{
    private static readonly AdapterInfo Lo = new("lo", "lo", "loopback", NetworkInterfaceType.Ethernet, IPAddress.Loopback, null);

    [Fact]
    public async Task RebalanceMovesTheExcessOffAnOverloadedLink()
    {
        using var hold = new TcpListener(IPAddress.Loopback, 0);
        hold.Start();
        var held = new List<Socket>();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var s = await hold.AcceptSocketAsync();
                lock (held) held.Add(s); // keep it open, like a long download
            }
        });
        var a = new DirectLink("a", () => Lo);
        var b = new DirectLink("b", () => Lo) { Weight = 0 };
        await using var proxy = new LocalProxy(new Balancer([a, b]), 0);
        proxy.Start();

        var clients = new List<TcpClient>();
        async Task OpenAsync(int count)
        {
        for (var i = 0; i < count; i++)
        {
            var c = new TcpClient();
            await c.ConnectAsync(IPAddress.Loopback, proxy.Port);
            var stream = c.GetStream();
            var port = ((IPEndPoint)hold.LocalEndpoint).Port;
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{port} HTTP/1.1\r\nHost: x\r\n\r\n"));
            var buf = new byte[256];
            var n = await stream.ReadAsync(buf);
            Assert.StartsWith("HTTP/1.1 200", Encoding.ASCII.GetString(buf, 0, n));
            clients.Add(c);
        }
        }
        await OpenAsync(10);
        Assert.Equal(10, a.Active);

        b.Weight = 1; // a link was added / reweighted while the connections are open
        Assert.Equal(5, proxy.Rebalance(_ => true));
        for (var i = 0; i < 50 && a.Active > 5; i++) await Task.Delay(20);
        Assert.Equal(5, a.Active);
        await OpenAsync(5); // the app reconnects the 5 closed downloads: the balancer puts them on b
        Assert.Equal(5, b.Active);
        Assert.Equal(0, proxy.Rebalance(_ => true));

        Assert.Equal(5, proxy.Rebalance(l => l == b)); // "b only" mode: everything left on a goes
        foreach (var c in clients) c.Dispose();
        lock (held) foreach (var s in held) s.Dispose();
    }

    [Fact]
    public async Task MissingDnsRecordDoesNotTakeTheLinkDown()
    {
        var a = new DirectLink("a", () => Lo);
        var balancer = new Balancer([a]);
        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAsync<LinkConnectException>(() =>
                balancer.ConnectAsync($"no-such-host-{Guid.NewGuid():N}.invalid", 80, default));
        Assert.False(a.IsDown);
    }

    [Fact]
    public async Task UnreachablePhoneFailsFastWithoutConnecting()
    {
        var phone = new PhoneLink("phone")
        {
            Endpoint = new PhoneEndpoint("10.168.99.150", 1080, null),
            Unroutable = true,
            RouteNote = "not on any of this PC's networks",
        };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<LinkConnectException>(() => phone.ConnectAsync("example.com", 443, default));
        Assert.True(e.LinkFault);
        Assert.False(await phone.ProbeAsync(default));
        Assert.Contains("not on any", phone.Status);
        Assert.True(watch.ElapsedMilliseconds < 1000);
    }

    [Fact]
    public async Task TickedAdaptersAllMissingFallBackToAutomatic()
    {
        var s = new Settings();
        s.LanAdapters.Add(new LanAdapterChoice { Id = "unplugged-wifi", Name = "Wi-Fi", Weight = 3 });
        await using var engine = new Engine(s);
        await engine.ApplyAsync(s); // resolves adapters
        var names = engine.Snapshot().Links.Select(l => l.Name).ToList();
        Assert.Contains("Direct: Wi-Fi", names);
        // The automatic fallback shows up only if this machine has an internet adapter to fall back to.
        var auto = Adapters.PickDirect(Adapters.List(), null, null);
        Assert.Equal(auto != null, names.Contains(Engine.AutoLanName));
        if (auto != null)
            Assert.Equal(3, engine.Snapshot().Links.First(l => l.Name == Engine.AutoLanName).Weight);
    }
}
