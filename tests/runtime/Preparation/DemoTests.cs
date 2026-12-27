using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using static System.IO.Path;

internal static partial class Preparation
{
    sealed class TestCache(HttpStatusCode status, string value) : HttpMessageHandler
    {
        internal readonly List<HttpMethod> Calls = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls.Add(request.Method);
            return Task.FromResult(request.Method == HttpMethod.Put
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : new HttpResponseMessage(status) { Content = new StringContent(value) });
        }
    }

    static void TestDemo(string temporary)
    {
        const string payload = "rules-msbuild-runtime-demo-cache-probe";
        foreach (var (readOnly, status, body) in new[]
        {
            (true, HttpStatusCode.NotFound, ""), (true, HttpStatusCode.OK, payload), (true, HttpStatusCode.OK, "corrupt"),
            (true, HttpStatusCode.Forbidden, ""), (false, HttpStatusCode.OK, payload),
        })
        {
            using var cache = new TestCache(status, body);
            using var client = new HttpClient(cache);
            void Probe() => ProbeCache("http://cache", readOnly, client);
            if (body == "corrupt")
                Reject(Probe, "bytes differ");
            else if (status == HttpStatusCode.Forbidden)
            {
                try { Probe(); throw new InvalidOperationException("Accepted forbidden cache request"); }
                catch (HttpRequestException error) when (error.StatusCode == status) { }
            }
            else
                Probe();
            Require(cache.Calls.SequenceEqual(readOnly ? [HttpMethod.Get] : new[] { HttpMethod.Put, HttpMethod.Get }), "Unexpected cache writes");
        }

        string root = Combine(temporary, "producer"), archive = Combine(temporary, "inputs.tar.gz");
        foreach (var folder in Auxiliary)
            Directory.CreateDirectory(Combine(root, folder));
        foreach (var name in new[] { "Source.cs", "BUILD.bazel", "MODULE.bazel.lock", "graph.generated.bzl", "nuget.lock.json",
            "mappings.json", "application.json", "runtime_test_settings.bzl", "native/source.tar", "suite-host/host.sh" })
            File.WriteAllText(Combine(root, name), name);
        File.WriteAllText(Combine(root, "MODULE.bazel"), "local_path_override(module_name=\"rules_msbuild\",path=\"/old/rules\")\n");
        File.CreateHardLink(Combine(root, "host/source.tar"), Combine(root, "native/source.tar"));
        var source = Combine(root, "Source.cs");
        File.SetUnixFileMode(source, (UnixFileMode)0x1b4);
        File.SetUnixFileMode(Combine(root, "native/source.tar"), (UnixFileMode)0x1b0);
        File.SetUnixFileMode(Combine(root, "suite-host/host.sh"), (UnixFileMode)0x1ed);
        var configurations = Enumerable.Range(0, 543).Select(index => new
        {
            Inputs = new[] { "Source.cs" }, OutputDirectories = index < 481 ? new[] { "out/" + index } : Array.Empty<string>(),
        });
        Write(Combine(root, "graph.generated.json"), new
        {
            Projects = new { App = new { Configurations = configurations } }, SharedInputs = Array.Empty<string>(),
            DefinitionDigests = new { }, Restore = new { Inputs = Array.Empty<string>() },
        });
        Write(Combine(root, "suite.json"), new { tests = new int[8] });
        Directory.CreateDirectory(Combine(root, "out/0"));
        File.WriteAllText(Combine(root, "out/0/App.dll"), "warm");
        Directory.CreateSymbolicLink(Combine(root, "bazel-bin"), Combine(root, "out/0"));

        var expected = Pack(root, archive);
        string destination = Combine(temporary, "consumer");
        Reject(() => Unpack(archive, new string('0', 64), destination), "digest differs");
        Require(!Directory.Exists(destination), "Extracted archive before validating digest");
        var consumer = Unpack(archive, expected, destination);
        Require(File.ReadAllText(Combine(consumer, "Source.cs")) == "Source.cs" &&
            File.GetUnixFileMode(Combine(consumer, "Source.cs")) == (UnixFileMode)0x1b4 &&
            File.GetUnixFileMode(Combine(consumer, "native/source.tar")) == (UnixFileMode)0x1b0 &&
            File.GetUnixFileMode(Combine(consumer, "suite-host/host.sh")).HasFlag(UnixFileMode.UserExecute), "Changed archive bytes or modes");
        Require(FileIdentities(consumer, ["native/source.tar", "host/source.tar"]).Select(p => p.Identity).Distinct().Count() == 1, "Lost hardlink");
        Require(!File.ReadAllText(Combine(consumer, "MODULE.bazel")).Contains("/old/rules") &&
            !Directory.Exists(Combine(consumer, "out")) && !Directory.Exists(Combine(consumer, "bazel-bin")), "Leaked producer state");

        foreach (var mutation in new[] { "mode", "special", "data", "traversal", "symlink" })
        {
            string altered = Combine(temporary, mutation + ".tar.gz");
            using (var input = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress))
            using (var reader = new TarReader(input))
            using (var output = new GZipStream(File.Create(altered), CompressionLevel.Fastest))
            using (var writer = new TarWriter(output))
            {
                while (reader.GetNextEntry(copyData: true) is { } entry)
                {
                    if (entry.Name == "workspace/Source.cs")
                    {
                        switch (mutation)
                        {
                            case "mode": entry.Mode ^= UnixFileMode.GroupWrite; break;
                            case "special": entry.Mode |= UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit; break;
                            case "data": entry.DataStream = new MemoryStream("changed"u8.ToArray()); break;
                            case "traversal": entry.Name = "../escaped"; break;
                            case "symlink": entry = new PaxTarEntry(TarEntryType.SymbolicLink, entry.Name) { LinkName = "/etc/passwd" }; break;
                        }
                    }
                    writer.WriteEntry(entry);
                }
            }
            string Import() => Unpack(altered, Digest(altered), Combine(temporary, mutation));
            if (mutation == "special")
                Require(File.GetUnixFileMode(Combine(Import(), "Source.cs")) == (UnixFileMode)0x1b4, "Retained special bits");
            else
                Reject(() => Import(), mutation switch { "traversal" => "Unsafe archive", "symlink" => "Unsupported archive", _ => "Source.cs" });
        }
        Require(!File.Exists(Combine(temporary, "escaped")), "Path traversal");
        File.Move(source, Combine(temporary, "outside.cs"));
        File.CreateSymbolicLink(source, Combine(temporary, "outside.cs"));
        Reject(() => Pack(root, archive), "symlink");
        File.Delete(source);
        File.Move(Combine(temporary, "outside.cs"), source);
        Directory.CreateDirectory(Combine(root, "app/bin"));
        File.WriteAllText(Combine(root, "app/bin/App.dll"), "warm");
        Reject(() => Pack(root, archive), "Generated auxiliary output");
    }
}
