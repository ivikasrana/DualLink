using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DualLink.Core;
using System.Net.NetworkInformation;

namespace DualLink.Tests;

public class BulkTests
{
    [Fact]
    public async Task LargeParallelDownloadsArriveIntactOverBothLinks()
    {
        const int size = 32 * 1024 * 1024;
        var payload = RandomNumberGenerator.GetBytes(size);
        var expected = SHA256.HashData(payload);

        var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                Socket s;
                try { s = await origin.AcceptSocketAsync(stop.Token); } catch { return; }
                _ = Task.Run(async () =>
                {
                    using var _ = s;
                    await s.SendAsync(payload, SocketFlags.None);
                    s.Shutdown(SocketShutdown.Send);
                });
            }
        });

        await using var phoneServer = new FakePhoneSocks();
        var direct = new DirectLink("direct", () => new AdapterInfo("lo", "lo", "", NetworkInterfaceType.Ethernet, IPAddress.Loopback, null));
        var phone = new PhoneLink("phone") { Endpoint = new PhoneEndpoint("127.0.0.1", phoneServer.Port, null) };
        await using var proxy = new LocalProxy(new Balancer([direct, phone]), 0);
        proxy.Start();

        async Task<byte[]> Download()
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, proxy.Port);
            await using var stream = new NetworkStream(socket);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{originPort} HTTP/1.1\r\n\r\n"));
            var header = new List<byte>();
            while (!Encoding.ASCII.GetString(header.ToArray()).EndsWith("\r\n\r\n"))
                header.Add((byte)stream.ReadByte());
            Assert.StartsWith("HTTP/1.1 200", Encoding.ASCII.GetString(header.ToArray()));
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            int n;
            long total = 0;
            while ((n = await stream.ReadAsync(buffer)) > 0) { sha.AppendData(buffer, 0, n); total += n; }
            Assert.Equal(size, total);
            return sha.GetHashAndReset();
        }

        var hashes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Download()));
        Assert.All(hashes, h => Assert.Equal(expected, h));
        Assert.Equal(3, direct.TotalConnections);
        Assert.Equal(3, phone.TotalConnections);
        Assert.True(direct.BytesDown >= 3L * size && phone.BytesDown >= 3L * size);
        stop.Cancel();
        origin.Stop();
    }
}
