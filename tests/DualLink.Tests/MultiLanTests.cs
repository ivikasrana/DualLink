using System.Net;
using System.Net.NetworkInformation;
using DualLink.Core;

namespace DualLink.Tests;

public class MultiLanTests
{
    [Fact]
    public void OldSingleAdapterSettingIsMigrated()
    {
        var s = new Settings { DirectAdapterId = "{abc}", DirectWeight = 3 }.Migrate();
        Assert.Equal("", s.DirectAdapterId);
        var only = Assert.Single(s.LanAdapters);
        Assert.Equal("{abc}", only.Id);
        Assert.Equal(3, only.Weight);
    }

    [Fact]
    public void SettingsRoundTripAndCloneIsDeep()
    {
        var path = Path.Combine(Path.GetTempPath(), $"duallink-{Guid.NewGuid():N}.json");
        try
        {
            var s = new Settings { PhoneAdapterId = "usb" };
            s.LanAdapters.Add(new LanAdapterChoice { Id = "a", Name = "Ethernet", Weight = 4 });
            s.LanAdapters.Add(new LanAdapterChoice { Id = "b", Name = "Wi-Fi", Weight = 2 });
            s.Save(path);
            var loaded = Settings.Load(path);
            Assert.Equal(["a", "b"], loaded.LanAdapters.Select(a => a.Id));
            Assert.Equal("usb", loaded.PhoneAdapterId);
            var copy = loaded.Clone();
            copy.LanAdapters[0].Weight = 9;
            Assert.Equal(4, loaded.LanAdapters[0].Weight);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task EngineMakesOneLinkPerPickedAdapter()
    {
        var s = new Settings { PhoneWeight = 1 };
        s.LanAdapters.Add(new LanAdapterChoice { Id = "missing-1", Name = "Ethernet", Weight = 4 });
        s.LanAdapters.Add(new LanAdapterChoice { Id = "missing-2", Name = "Wi-Fi 2", Weight = 2 });
        await using var engine = new Engine(s);
        var names = engine.Snapshot().Links.Select(l => l.Name).ToList();
        Assert.Equal(["Direct: Ethernet", "Direct: Wi-Fi 2", Engine.PhoneName], names);
        Assert.Equal([4.0, 2.0, 1.0], engine.Snapshot().Links.Select(l => l.Weight));

        var next = engine.WithWeights(s, new Dictionary<string, double> { ["Direct: Wi-Fi 2"] = 5, [Engine.PhoneName] = 0.5 });
        Assert.Equal(5, next.LanAdapters[1].Weight);
        Assert.Equal(4, next.LanAdapters[0].Weight);
        Assert.Equal(0.5, next.PhoneWeight);

        s.LanAdapters.Clear();
        await engine.ApplyAsync(s);
        Assert.Equal([Engine.AutoLanName, Engine.PhoneName], engine.Snapshot().Links.Select(l => l.Name));
    }

    [Fact]
    public async Task ThreeLanLinksShareTheLoad()
    {
        await using var origin = new FakeOrigin();
        AdapterInfo Lo(string id) => new(id, id, "loopback", NetworkInterfaceType.Ethernet, IPAddress.Loopback, null);
        var links = new[] { new DirectLink("a", () => Lo("a")), new DirectLink("b", () => Lo("b")), new DirectLink("c", () => Lo("c")) };
        links[0].Weight = 2;
        await using var proxy = new LocalProxy(new Balancer(links), 0);
        proxy.Start();
        using var http = new HttpClient(new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{proxy.Port}"),
            UseProxy = true,
            PooledConnectionLifetime = TimeSpan.Zero,
        });
        await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => http.GetStringAsync($"http://127.0.0.1:{origin.Port}/file")));
        Assert.All(links, l => Assert.True(l.TotalConnections > 3, $"{l.Name}={l.TotalConnections}"));
        Assert.Equal(40, links.Sum(l => l.TotalConnections));
    }
}

public class LastWorkingTests
{
    private static LinkSnapshot Link(string name, bool up, long bytes, double weight = 1) =>
        new(name, up, true, "", null, 0, 0, 0, 0, bytes, 0, weight);

    private static EngineSnapshot Snap(BalanceMode mode, params LinkSnapshot[] links) => new(true, 7890, mode, links, null);

    [Fact]
    public void WorkingNeedsEveryUsedLinkToCarryTraffic()
    {
        const long mb = 1024 * 1024;
        Assert.True(Settings.IsWorking(Snap(BalanceMode.Balance, Link("Direct: vSwitch", true, 5 * mb), Link(Engine.PhoneName, true, 2 * mb))));
        Assert.False(Settings.IsWorking(Snap(BalanceMode.Balance, Link("Direct: vSwitch", true, 5 * mb), Link(Engine.PhoneName, true, 0))));
        Assert.False(Settings.IsWorking(Snap(BalanceMode.Balance, Link("Direct: vSwitch", true, 5 * mb), Link(Engine.PhoneName, false, 9 * mb))));
        // A link turned off by weight 0, or excluded by the mode, does not have to carry traffic.
        Assert.True(Settings.IsWorking(Snap(BalanceMode.Balance, Link("Direct: vSwitch", true, 5 * mb), Link(Engine.PhoneName, true, 0, 0))));
        Assert.True(Settings.IsWorking(Snap(BalanceMode.DirectOnly, Link("Direct: vSwitch", true, 5 * mb), Link(Engine.PhoneName, false, 0))));
        Assert.False(Settings.IsWorking(new EngineSnapshot(false, 7890, BalanceMode.Balance, [], null)));
    }
}
