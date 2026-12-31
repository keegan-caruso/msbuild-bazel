using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

internal static partial class Relay
{
    static readonly TimeSpan DrainIdle = TimeSpan.FromSeconds(30);

    static (string Host, int Port) Endpoint(string url, bool allowHttp)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(allowHttp && uri.Scheme == "http")) || uri.UserInfo.Length != 0 ||
            uri.Host.Length == 0 || IPAddress.TryParse(uri.Host, out _) || uri.Host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
            throw new ArgumentException("Relay requires HTTPS with a DNS hostname and no credentials; --allow-http permits private HTTP transport.");
        if (uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Shared cache relay URL cannot contain a query or fragment");
        return (uri.Host, uri.Port);
    }

    static void MapHost(string path, string hostname)
    {
        var text = File.Exists(path) ? File.ReadAllText(path) : "";
        if (text.Split('\n').Select(line => line.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Any(fields => fields.Length > 1 && fields[0] == "127.0.0.1" && fields.Skip(1).Contains(hostname))) return;
        File.AppendAllText(path, "\n127.0.0.1 " + hostname + "\n");
    }

    internal static int Guest(string[] args)
    {
        string? url = null, socket = null, ready = null;
        string hosts = "/etc/hosts";
        bool allowHttp = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--allow-http") { allowHttp = true; continue; }
            string option = args[i], value;
            int equals = option.IndexOf('=');
            if (equals >= 0) { value = option[(equals + 1)..]; option = option[..equals]; }
            else
            {
                if (++i == args.Length) throw new ArgumentException("Missing relay option value: " + option);
                value = args[i];
            }
            switch (option)
            {
                case "--url": url = value; break;
                case "--socket": socket = value; break;
                case "--ready": ready = value; break;
                case "--hosts": hosts = value; break;
                default: throw new ArgumentException("Unknown relay option: " + option);
            }
        }
        if (url == null || socket == null || ready == null) throw new ArgumentException("Expected --url, --socket and --ready");
        var endpoint = Endpoint(url, allowHttp);
        using var server = new Listener(new IPEndPoint(IPAddress.Loopback, endpoint.Port),
            () => new UnixDomainSocketEndPoint(socket));
        // Verify the mount before changing guest DNS or publishing readiness.
        using (var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            probe.Connect(new UnixDomainSocketEndPoint(socket));
        MapHost(hosts, endpoint.Host);
        File.WriteAllText(ready, "");
        using var quit = new ManualResetEventSlim();
        using var term = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; quit.Set(); });
        using var interrupt = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; quit.Set(); });
        try { quit.Wait(); }
        finally { File.Delete(ready); }
        return 0;
    }

    internal static IDisposable Listen(string socketPath, int port)
    {
        if (port is < 1 or > 65535) throw new ArgumentException("Invalid upstream TCP port");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(socketPath))!);
        return new Listener(new UnixDomainSocketEndPoint(socketPath), () => new IPEndPoint(IPAddress.Loopback, port), socketPath);
    }

    sealed class Listener : IDisposable
    {
        readonly Socket listener;
        readonly CancellationTokenSource stop = new();
        readonly Task accept;
        readonly string? socketPath;
        readonly System.Collections.Concurrent.ConcurrentDictionary<Socket, byte> connections = new();
        internal int Port => ((IPEndPoint)listener.LocalEndPoint!).Port;

        internal Listener(EndPoint address, Func<EndPoint> upstream, string? path = null, TimeSpan? idle = null)
        {
            socketPath = path;
            listener = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                listener.Bind(address);
                if (path != null && !OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                listener.Listen(64);
            }
            catch { listener.Dispose(); throw; }
            accept = Accept();
            async Task Accept()
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        var client = await listener.AcceptAsync(stop.Token);
                        connections.TryAdd(client, 0);
                        _ = Forward(client);
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) when (stop.IsCancellationRequested) { }
            }
            async Task Forward(Socket client)
            {
                using (client)
                using (var target = new Socket(upstream().AddressFamily, SocketType.Stream, ProtocolType.Unspecified))
                {
                    connections.TryAdd(target, 0);
                    try
                    {
                        using var connect = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        connect.CancelAfter(TimeSpan.FromSeconds(30));
                        await target.ConnectAsync(upstream(), connect.Token);
                        await Pump(client, target, idle ?? DrainIdle, stop.Token);
                    }
                    catch (Exception error) when (error is SocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
                    finally { connections.TryRemove(client, out _); connections.TryRemove(target, out _); }
                }
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Dispose();
            foreach (var connection in connections.Keys) connection.Dispose();
            accept.GetAwaiter().GetResult();
            stop.Dispose();
            if (socketPath != null) File.Delete(socketPath);
        }
    }

    static async Task Pump(Socket first, Socket second, TimeSpan idle, CancellationToken cancellation = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        object gate = new();
        bool draining = false;
        void Progress(bool eof = false)
        {
            lock (gate)
            {
                draining |= eof;
                if (draining) stop.CancelAfter(idle);
            }
        }
        async Task Copy(Socket source, Socket destination)
        {
            byte[] buffer = new byte[65536];
            try
            {
                while (true)
                {
                    int received = await source.ReceiveAsync(buffer, SocketFlags.None, stop.Token);
                    if (received == 0)
                    {
                        try { destination.Shutdown(SocketShutdown.Send); }
                        catch (SocketException) { }
                        Progress(eof: true);
                        return;
                    }
                    int offset = 0;
                    while (offset < received)
                    {
                        int sent = await destination.SendAsync(buffer.AsMemory(offset, received - offset), SocketFlags.None, stop.Token);
                        if (sent == 0) throw new IOException("Relay peer stopped accepting bytes");
                        offset += sent;
                        Progress();
                    }
                }
            }
            catch { stop.Cancel(); throw; }
        }
        try { await Task.WhenAll(Copy(first, second), Copy(second, first)); }
        catch (Exception error) when (error is SocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
    }
}
