using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;

internal sealed partial class Qualification
{
    private const string BootstrapPath = "prereqs/packages/archive/Private.SourceBuilt.Artifacts.Bootstrap.tar.gz";
    private sealed record Pin(string url, string sha256, long bytes)
    {
        public string Filename() => GetFileName(new Uri(url).AbsolutePath);

        public void Verify(string path) =>
            Require(File.Exists(path) && new FileInfo(path).Length == bytes && Digest(path) == sha256,
                "Acquisition identity mismatch at " + path);
    }

    private void Bootstrap(Options options)
    {
        bool acquire = options.Flag("acquire"), verify = options.Flag("verify");
        Require(!(acquire && verify), "Select either --acquire or --verify");
        var root = options.Paths(1).Single();
        var pin = Read(Combine(Here, "pin-linux-x64.json"));
        Pin Parse(string key) => pin[key]!.Deserialize<Pin>()!;
        var raw = Parse("previouslySourceBuiltArtifacts");
        if (acquire || verify) Acquire(root, [Parse("bootstrapSdk"), raw, Parse("controllerSdk")], verify);
        else Console.WriteLine(JsonSerializer.Serialize(RestoreBootstrap(root, raw), Format));
    }

    private void Acquire(string root, Pin[] inputs, bool verifyOnly)
    {
        var missing = new Dictionary<string, Pin>();
        foreach (var pin in inputs)
        {
            var name = pin.Filename();
            Require(name is not ("" or "." or ".."), "Invalid archive name");
            var path = Combine(root, name);
            if (verifyOnly || File.Exists(path)) pin.Verify(path);
            else missing.Add(name, pin);
        }
        if (missing.Count == 0) return;

        Directory.CreateDirectory(root);
        var temporary = Directory.CreateDirectory(Combine(root, GetRandomFileName()));
        try
        {
            string workspace = Combine(temporary.FullName, "workspace"), output = Combine(temporary.FullName, "base");
            Directory.CreateDirectory(workspace);
            List<string> module = [
                "module(name=\"sdk_acquisition\")",
                "http_file=use_repo_rule(\"@bazel_tools//tools/build_defs/repo:http.bzl\",\"http_file\")"
            ];
            List<string> labels = [];
            foreach (var (name, pin) in missing)
            {
                var repo = "archive_" + labels.Count;
                module.Add($"http_file(name=\"{repo}\",url={JsonSerializer.Serialize(pin.url)},sha256={JsonSerializer.Serialize(pin.sha256)},downloaded_file_path={JsonSerializer.Serialize(name)})");
                labels.Add($"@{repo}//file");
            }
            File.WriteAllLines(Combine(workspace, "MODULE.bazel"), module);
            File.WriteAllText(Combine(workspace, "BUILD.bazel"), $"filegroup(name=\"source\",srcs={JsonSerializer.Serialize(labels)})\n");
            var result = Run(workspace, ["--batch", "--ignore_all_rc_files", "--output_base=" + output, "cquery", "//:source", "--output=files"]);
            foreach (var path in result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var name = GetFileName(path);
                Require(path.StartsWith("external/", StringComparison.Ordinal) && !path.Split('/').Contains("..") && missing.ContainsKey(name),
                    "Unexpected Bazel repository artifact " + path);
                var staged = Combine(temporary.FullName, name);
                File.Copy(Combine(output, path), staged);
                missing[name].Verify(staged);
                // Publish a private copy atomically. A concurrent winner must match the same pin.
                var target = Combine(root, name);
                try { File.CreateHardLink(target, staged); }
                catch (IOException) when (File.Exists(target)) { missing[name].Verify(target); }
                missing.Remove(name);
            }
            Require(missing.Count == 0, "Incomplete Bazel source acquisition");
        }
        finally { temporary.Delete(true); }
    }

    private static IEnumerable<TarEntry> Entries(string archive)
    {
        using var file = File.OpenRead(archive);
        using var stream = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(stream);
        while (tar.GetNextEntry() is { } entry) yield return entry;
    }

    private static bool Regular(TarEntry entry) => entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile;
    private static string Name(TarEntry entry) => entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
    private static string Hash(TarEntry entry) => Convert.ToHexStringLower(SHA256.HashData(entry.DataStream ?? Stream.Null));

    private object RestoreBootstrap(string root, Pin pin)
    {
        const string props = "PackageVersions.props";
        var output = Combine(root, BootstrapPath);
        var archiveDirectory = GetDirectoryName(output)!;
        var raw = Combine(archiveDirectory, pin.Filename());
        pin.Verify(raw);
        Require(!Path.Exists(output), "Bootstrap output already exists");
        var working = Combine(root, "artifacts/prep-bootstrap");
        Fresh(working);
        foreach (var entry in Entries(raw))
        {
            if (Name(entry) != props) continue;
            Require(Regular(entry), "Expected regular " + props);
            using var file = File.Create(Combine(working, props));
            entry.DataStream?.CopyTo(file);
            break;
        }
        Require(File.Exists(Combine(working, props)), "Raw source-built archive lacks " + props);
        var project = Combine(root, "eng/bootstrap/buildBootstrapPreviouslySB.csproj");
        var config = Combine(root, "src/sdk/NuGet.config");
        var stagedProject = Combine(working, GetFileName(project));
        File.Copy(project, stagedProject);
        File.Copy(config, Combine(working, "NuGet.config"));
        Directory.CreateDirectory(Combine(root, "artifacts/log"));
        var result = Run(root, ["restore", stagedProject, "/bl:artifacts/log/prep-bootstrap.binlog",
            "/fileLoggerParameters:LogFile=artifacts/log/prep-bootstrap.log", "/p:ArchiveDir=" + archiveDirectory + "/",
            "/p:PortableTargetRid=linux-x64"], executable: Combine(root, ".dotnet/dotnet"),
            environment: new() { ["DOTNET_ROOT"] = Combine(root, ".dotnet") });
        Console.Error.Write(result.Log);
        Require(File.Exists(output), "Upstream Restore target did not create bootstrap archive");
        HashSet<string> seen = [];
        List<object> members = [];
        foreach (var entry in Entries(output))
        {
            var name = Name(entry);
            Require(Regular(entry) && !name.Contains('/') && seen.Add(name), "Unexpected generated bootstrap archive member " + name);
            members.Add(new { name, bytes = entry.Length, sha256 = Hash(entry) });
        }
        Require(seen.Contains(props) && seen.Any(name => name.EndsWith(".nupkg", StringComparison.Ordinal)),
            "Generated bootstrap archive lacks package inventory");
        var report = new
        {
            portableRid = "linux-x64", rawArchiveSha256 = pin.sha256, projectSha256 = Digest(project),
            nugetConfigSha256 = Digest(config), bootstrapArchiveSha256 = Digest(output),
            bootstrapArchiveBytes = new FileInfo(output).Length, members
        };
        Write(Combine(root, "artifacts/log/bootstrap-inputs.json"), report);
        return report;
    }

    private sealed record Payload(int Mode, string Identity, bool HardLink, long? Size);
    private static Dictionary<string, Payload> Payloads(string archive)
    {
        Dictionary<string, Payload> files = [];
        foreach (var entry in Entries(archive))
        {
            if (entry.EntryType == TarEntryType.Directory) continue;
            var name = Name(entry);
            Require(Regular(entry) || entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink, "Unsupported SDK archive member " + name);
            var payload = Regular(entry) ? new Payload((int)entry.Mode, Hash(entry), false, entry.Length)
                : new Payload((int)entry.Mode, entry.LinkName, entry.EntryType == TarEntryType.HardLink, null);
            Require(files.TryAdd(name, payload), "Duplicate SDK archive entry " + name);
        }
        return files;
    }

    private static void Compare(Options options)
    {
        var paths = options.Paths(3);
        var first = Payloads(paths[0]);
        var second = Payloads(paths[1]);
        var added = second.Keys.Except(first.Keys).Order(StringComparer.Ordinal).ToArray();
        var removed = first.Keys.Except(second.Keys).Order(StringComparer.Ordinal).ToArray();
        var changed = first.Keys.Intersect(second.Keys).Where(x => first[x] != second[x]).Order(StringComparer.Ordinal).ToArray();
        var report = JsonSerializer.SerializeToNode(new
        {
            firstFiles = first.Count, secondFiles = second.Count, unchangedFiles = first.Count - removed.Length - changed.Length,
            added, removed, changed, changedExtensions = changed.GroupBy(x => GetExtension(x)).ToDictionary(x => x.Key!, x => x.Count()),
            byteIdenticalPayload = added.Length + removed.Length + changed.Length == 0
        })!;
        Write(paths[2], report);
        foreach (string key in new[] { "added", "removed", "changed" }) report[key] = report[key]!.AsArray().Count;
        Console.WriteLine(report.ToJsonString(Format));
    }

    // Preserve unevaluated MSBuild operations, including ancestor conditions and metadata attributes.
    private static object[] References(string project)
    {
        static Dictionary<string, string> Attributes(XElement element) =>
            element.Attributes().ToDictionary(x => x.Name.ToString(), x => x.Value);
        return XDocument.Load(project).Descendants("RepositoryReference").Select(x => new
        {
            attributes = Attributes(x),
            conditions = x.AncestorsAndSelf().Reverse().Attributes("Condition").Select(a => a.Value),
            metadata = x.Elements().Select(m => new { name = m.Name.ToString(), value = m.Value, attributes = Attributes(m) })
        }).ToArray();
    }

    private static void Definitions(Options options)
    {
        var arch = options.Value("architecture") ?? "arm64";
        Require(arch is "arm64" or "x64", "Unsupported architecture");
        var paths = options.Paths(2);
        var pin = Read(Combine(Here, "pin.json"));
        pin["configuration"]!["architecture"] = arch;
        var source = paths[0];
        foreach (var (name, expected) in pin["definitionHashes"]!.AsObject())
            Require(Digest(Combine(source, name)) == expected!.ToString(), "Pinned definition changed " + name);
        var manifest = Read(Combine(source, "src/source-manifest.json"));
        var repositories = manifest["repositories"]!.AsArray();
        foreach (var row in repositories)
            row!["declaredReferences"] = JsonSerializer.SerializeToNode(References(Combine(source, "repo-projects", row["path"] + ".proj")));
        Write(paths[1], new
        {
            schemaVersion = 1, sourceRevision = pin["sourceRevision"], configuration = pin["configuration"],
            bootstrap = Read(Combine(source, "global.json")), repositories, submodules = manifest["submodules"],
            sharedReferenceOperations = References(Combine(source, "repo-projects/Directory.Build.targets")),
            graphStatus = "unevaluated declarations; do not use as a build graph"
        });
        Console.WriteLine($"Inventoried {repositories.Count} repositories with unevaluated conditions.");
    }
}
