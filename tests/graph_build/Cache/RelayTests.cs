using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

internal static partial class Relay
{
    internal static void Test(string tempDirectory)
    {
        static void Check(bool value, string message) { if (!value) throw new InvalidDataException(message); }
        Check(Endpoint("https://cache.example:8443/path", false) == ("cache.example", 8443), "HTTPS endpoint");
        Check(Endpoint("https://cache.example", false).Port == 443 && Endpoint("http://cache.example", true).Port == 80, "Default relay port");
        foreach (string url in new[] { "http://cache.example", "https://127.0.0.1", "https://user:secret@cache.example", "https://bad%20host", "https://cache.example?q=1", "https://cache.example#fragment" })
        {
            bool rejected = false;
            try { Endpoint(url, false); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "Accepted invalid relay endpoint: " + url);
        }
        string hosts = Path.Combine(tempDirectory, "relay-hosts");
        File.WriteAllText(hosts, "127.0.0.1 localhost # cache.example");
        MapHost(hosts, "cache.example"); MapHost(hosts, "cache.example");
        Check(File.ReadAllText(hosts) == "127.0.0.1 localhost # cache.example\n127.0.0.1 cache.example\n", "Repeated host mapping");
        if (!Socket.OSSupportsUnixDomainSockets) return;
        // Bazel runfiles/temp roots can exceed AF_UNIX's small path limit.
        string sockets = Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp", "msb-relay-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(sockets);
        try { TransportTests().GetAwaiter().GetResult(); }
        finally { Directory.Delete(sockets, true); }
        Console.WriteLine("Relay transport checks passed");

        async Task TransportTests()
        {
            // Exercise the public Unix-to-loopback listener, including byte order
            // and responses produced only after the client has half-closed.
            using var upstream = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            upstream.Bind(new IPEndPoint(IPAddress.Loopback, 0)); upstream.Listen();
            string path = Path.Combine(sockets, "relay.sock");
            using (Listen(path, ((IPEndPoint)upstream.LocalEndPoint!).Port))
            using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await client.ConnectAsync(new UnixDomainSocketEndPoint(path), limit.Token);
                using var target = await upstream.AcceptAsync(limit.Token);
                byte[] bytes = Enumerable.Range(0, 262144).Select(i => (byte)i).ToArray();
                var response = Task.Run(async () =>
                {
                    byte[] request = await Receive(target, limit.Token);
                    Check(request.SequenceEqual(bytes), "Relay request bytes changed");
                    Array.Reverse(request);
                    await Send(target, request, limit.Token);
                    target.Shutdown(SocketShutdown.Send);
                });
                await Send(client, bytes, limit.Token); client.Shutdown(SocketShutdown.Send);
                Check((await Receive(client, limit.Token)).SequenceEqual(bytes.Reverse()), "Relay response bytes changed");
                await response;
            }
            Check(!File.Exists(path), "Listener left its socket behind");
            foreach (bool reverse in new[] { false, true })
            {
                await Drain(reverse, 0); // An open peer cannot retain a half-closed connection forever.
                await Drain(reverse, 1); // Delayed response remains readable.
                await Drain(reverse, 6); // Reverse progress extends the idle deadline.
                await Blocked(reverse); // A reverse write blocked by backpressure is also bounded.
            }
        }

        async Task Drain(bool reverse, int chunks)
        {
            var (client, left) = await Pair(); var (right, server) = await Pair();
            using (client) using (left) using (right) using (server)
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                Socket request = reverse ? server : client, response = reverse ? client : server;
                var pump = Pump(left, right, TimeSpan.FromMilliseconds(180), limit.Token);
                request.Shutdown(SocketShutdown.Send);
                var watch = Stopwatch.StartNew();
                Check((await Receive(response, limit.Token)).Length == 0, "Half-close was not forwarded");
                for (int i = 0; i < chunks; i++)
                {
                    await Task.Delay(60, limit.Token);
                    await Send(response, [(byte)'x'], limit.Token);
                    byte[] value = new byte[1];
                    Check(await request.ReceiveAsync(value, SocketFlags.None, limit.Token) == 1 && value[0] == 'x', "Reverse drain lost progress");
                }
                await pump.WaitAsync(limit.Token);
                Check(watch.Elapsed >= TimeSpan.FromMilliseconds(chunks == 6 ? 350 : 100) && watch.Elapsed < TimeSpan.FromSeconds(3), "Drain was not bounded or extended");
            }
        }

        async Task Blocked(bool reverse)
        {
            var (client, left) = await Pair(); var (right, server) = await Pair();
            using (client) using (left) using (right) using (server)
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                Socket request = reverse ? server : client, response = reverse ? client : server;
                left.SendBufferSize = right.SendBufferSize = request.ReceiveBufferSize = 4096;
                var pump = Pump(left, right, TimeSpan.FromMilliseconds(180), limit.Token);
                request.Shutdown(SocketShutdown.Send);
                Check((await Receive(response, limit.Token)).Length == 0, "Blocked test half-close");
                var write = Send(response, new byte[8 * 1024 * 1024], limit.Token);
                await pump.WaitAsync(TimeSpan.FromSeconds(3));
                Check(!limit.IsCancellationRequested, "Blocked drain exceeded its own deadline");
                limit.Cancel();
                try { await write; } catch (Exception error) when (error is OperationCanceledException or SocketException) { }
            }
        }
    }

    static async Task<(Socket Client, Socket Server)> Pair()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0)); listener.Listen();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listener.LocalEndPoint!);
        return (client, await listener.AcceptAsync());
    }

    static async Task Send(Socket socket, byte[] data, CancellationToken cancellation)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int sent = await socket.SendAsync(data.AsMemory(offset), SocketFlags.None, cancellation);
            if (sent == 0) throw new IOException("Test peer closed");
            offset += sent;
        }
    }

    static async Task<byte[]> Receive(Socket socket, CancellationToken cancellation)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[65536];
        int count;
        while ((count = await socket.ReceiveAsync(buffer, SocketFlags.None, cancellation)) != 0) output.Write(buffer, 0, count);
        return output.ToArray();
    }
}
