using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DualLink.Tests;

/// <summary>Minimal HTTP origin: answers every request with "hello from origin", one request per connection.</summary>
public sealed class FakeOrigin : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public const string Body = "hello from origin";

    public FakeOrigin()
    {
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                Socket s;
                try { s = await listener.AcceptSocketAsync(stop.Token); }
                catch { return; }
                _ = Task.Run(async () =>
                {
                    using var socket = s;
                    var buf = new byte[8192];
                    var len = 0;
                    try
                    {
                        while (!Encoding.ASCII.GetString(buf, 0, len).Contains("\r\n\r\n"))
                        {
                            var n = await socket.ReceiveAsync(buf.AsMemory(len), SocketFlags.None);
                            if (n == 0) return;
                            len += n;
                        }
                        var reply = $"HTTP/1.1 200 OK\r\nContent-Length: {Body.Length}\r\nConnection: close\r\n\r\n{Body}";
                        await socket.SendAsync(Encoding.ASCII.GetBytes(reply), SocketFlags.None);
                        socket.Shutdown(SocketShutdown.Send);
                        while (await socket.ReceiveAsync(buf, SocketFlags.None) > 0) { }
                    }
                    catch (SocketException) { }
                });
            }
        });
    }

    public ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener.Stop();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Behaves like ProxyApp's Socks5Proxy: optional user "proxyapp" + key, CONNECT with domain names.</summary>
public sealed class FakePhoneSocks : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly string? key;
    private int connections;
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public int Connections => Volatile.Read(ref connections);
    public List<string> Targets { get; } = [];

    public FakePhoneSocks(string? key = null)
    {
        this.key = key;
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                Socket s;
                try { s = await listener.AcceptSocketAsync(stop.Token); }
                catch { return; }
                _ = Task.Run(() => Serve(s));
            }
        });
    }

    private async Task Serve(Socket client)
    {
        using var _ = client;
        try
        {
            var head = await Read(client, 2);
            var methods = await Read(client, head[1]);
            var method = key == null ? (byte)0 : (byte)2;
            if (!methods.Contains(method))
            {
                await client.SendAsync(new byte[] { 5, 0xFF }, SocketFlags.None);
                return;
            }
            await client.SendAsync(new byte[] { 5, method }, SocketFlags.None);
            if (key != null)
            {
                await Read(client, 1);
                var user = Encoding.UTF8.GetString(await Read(client, (await Read(client, 1))[0]));
                var pass = Encoding.UTF8.GetString(await Read(client, (await Read(client, 1))[0]));
                var ok = user == "proxyapp" && pass == key;
                await client.SendAsync(new byte[] { 1, ok ? (byte)0 : (byte)1 }, SocketFlags.None);
                if (!ok) return;
            }
            var req = await Read(client, 4);
            string host = req[3] switch
            {
                1 => new IPAddress(await Read(client, 4)).ToString(),
                3 => Encoding.ASCII.GetString(await Read(client, (await Read(client, 1))[0])),
                _ => throw new IOException("unsupported"),
            };
            var p = await Read(client, 2);
            var port = (p[0] << 8) | p[1];
            lock (Targets) Targets.Add($"{host}:{port}");
            Interlocked.Increment(ref connections);

            var upstream = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await upstream.ConnectAsync(host == "origin.test" ? "127.0.0.1" : host, port);
            }
            catch (SocketException)
            {
                await client.SendAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 }, SocketFlags.None);
                return;
            }
            await client.SendAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, SocketFlags.None);
            using var up = upstream;
            await Task.WhenAll(Pump(client, up), Pump(up, client));
        }
        catch (Exception e) when (e is SocketException or IOException) { }
    }

    private static async Task Pump(Socket from, Socket to)
    {
        var buf = new byte[16384];
        try
        {
            int n;
            while ((n = await from.ReceiveAsync(buf, SocketFlags.None)) > 0)
                await to.SendAsync(buf.AsMemory(0, n), SocketFlags.None);
            to.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private static async Task<byte[]> Read(Socket s, int count)
    {
        var b = new byte[count];
        var r = 0;
        while (r < count)
        {
            var n = await s.ReceiveAsync(b.AsMemory(r), SocketFlags.None);
            if (n == 0) throw new IOException("closed");
            r += n;
        }
        return b;
    }

    public ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener.Stop();
        return ValueTask.CompletedTask;
    }
}
