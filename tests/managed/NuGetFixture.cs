using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

public abstract class NuGetFixture : ToolFixture
{
    protected const string EmptySources = "<configuration><packageSources><clear/></packageSources></configuration>";
    protected const string PackageName = "fixture.cache.1.0.0.nupkg";

    protected string[] Update(string workspace, string project) =>
        [Runner, "nuget-update", workspace, SDK, project, "--distdir", PathOf("distdir")];

    protected static void ExpectSuccess(string[] args, IDictionary<string, string?>? environment = null)
    {
        var result = Run(Dotnet, args, env: environment);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
    }

    protected sealed class PackageFeed : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource shutdown = new();
        private readonly Task server;
        private int downloads;

        public string Address { get; }
        public byte[] Package { get; } = CreatePackage();
        public int Downloads => Volatile.Read(ref downloads);

        public PackageFeed()
        {
            listener.Start();
            Address = $"http://{listener.LocalEndpoint}";
            server = Serve(shutdown.Token);
        }

        private static byte[] CreatePackage()
        {
            using var data = new MemoryStream();
            using (var archive = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("Fixture.Cache.nuspec").Open()))
                    writer.Write("<package><metadata><id>Fixture.Cache</id><version>1.0.0</version><authors>fixture</authors><description>cache control</description></metadata></package>");
                using var props = new StreamWriter(archive.CreateEntry("buildTransitive/Fixture.Cache.props").Open());
                props.Write("<Project/>");
            }
            return data.ToArray();
        }

        private async Task Serve(CancellationToken token)
        {
            const string packagePath = "/flat/fixture.cache/1.0.0/" + PackageName;
            var index = Encoding.UTF8.GetBytes($$"""{"version":"3.0.0","resources":[{"@id":"{{Address}}/flat/","@type":"PackageBaseAddress/3.0.0"}]}""");
            var hash = Encoding.ASCII.GetBytes(Convert.ToBase64String(SHA512.HashData(Package)));
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                var request = await reader.ReadLineAsync(token);
                while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }

                byte[]? body = request?.Split(' ') switch
                {
                    ["GET", "/index.json", _] => index,
                    ["GET", "/flat/fixture.cache/index.json", _] => """{"versions":["1.0.0"]}"""u8.ToArray(),
                    ["GET", packagePath, _] => Package,
                    ["GET", packagePath + ".sha512", _] => hash,
                    _ => null
                };
                if (body == Package)
                    Interlocked.Increment(ref downloads);
                var status = body == null ? "404 Not Found" : "200 OK";
                var type = body == Package ? "application/octet-stream" : "application/json";
                var headers = $"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Type: {type}\r\nContent-Length: {body?.Length ?? 0}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), token);
                if (body != null)
                    await stream.WriteAsync(body, token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await shutdown.CancelAsync();
            try { await server; }
            catch (OperationCanceledException ex) when (ex.CancellationToken == shutdown.Token) { }
            finally
            {
                listener.Dispose();
                shutdown.Dispose();
            }
        }
    }
}
