using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;
using static RuntimePins;

internal static partial class Program
{
    const string Stable = "/__rules_msbuild_graph/output/workspace";
    const string StableSdk = "/__rules_msbuild_graph/sdk";
    const string Config = "<configuration><packageSources><clear/><add key=\"declared\" value=\".package-source\"/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>";
    static string Sdk => Absolute(Env("RULES_MSBUILD_DOTNET_ROOT") ?? throw new ArgumentException("Missing SDK root"));
    static string Dotnet => Combine(Sdk, "dotnet");
    static string[] Entries(JsonNode contract) => contract["Entries"] is JsonArray { Count: > 0 } ?
        contract.Strings("Entries").ToArray() : [contract.Text("Entry")];
    static string BundledVersions(JsonNode contract) =>
        "-p:NETCoreSdkBundledVersionsProps=" + StableSdk + "/sdk/" + contract.Text("SdkVersion") + "/Microsoft.NETCoreSdk.BundledVersions.props";

    static void CopyTree(string source, string destination, params string[] ignore)
    {
        Fresh(destination);
        Directory.CreateDirectory(destination);
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            var file = GetFileName(path);
            if (ignore.Contains(file) || ignore.Length != 0 && file.StartsWith("bazel-", StringComparison.Ordinal)) continue;
            var target = Combine(destination, file);
            if (Directory.Exists(path))
            {
                Require(new DirectoryInfo(path).LinkTarget == null, "Unexpected directory link: " + path);
                CopyTree(path, target, ignore);
            }
            else File.Copy(path, target);
        }
    }

    static string ExtractSource(string archive, string target, string destination)
    {
        Require(Digest(archive) == SourceSha256, "Pinned runtime source archive changed");
        Fresh(target);
        Directory.CreateDirectory(target);
        using var input = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
        TarFile.ExtractToDirectory(input, target, overwriteFiles: false);
        var source = Combine(target, destination);
        Directory.Move(Combine(target, "runtime-" + Commit), source);
        return source;
    }

    sealed record Package(string Id, string Version, string Runfile)
    {
        [System.Text.Json.Serialization.JsonIgnore] internal string FileName => $"{Id}.{Version}.nupkg";
    }

    static string ContentHash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToBase64String(SHA512.HashData(file));
    }

    static Package Expand(string archive, string packages, JsonObject? supplemental = null)
    {
        using var zip = ZipFile.OpenRead(archive);
        using var spec = zip.Entries.First(e => e.FullName.EndsWith(".nuspec", StringComparison.Ordinal)).Open();
        var metadata = XDocument.Load(spec);
        string Field(string name)
        {
            var value = metadata.Descendants().First(e => e.Name.LocalName == name).Value.ToLowerInvariant();
            Require(value is not ("" or ".") && !value.Contains("..") && !value.Contains('/') && !value.Contains('\\'), "Invalid " + name);
            return value;
        }
        var id = Field("id");
        var version = Field("version");
        var row = new Package(id, version, id + "/" + version);
        if (supplemental?[row.Runfile] is JsonNode pin)
            Require(Digest(archive) == pin.Text("sha256"), "Supplemental archive changed: " + row.Runfile);
        var destination = Combine(packages, row.Runfile);
        Fresh(destination);
        zip.ExtractToDirectory(destination);
        var file = Combine(destination, row.FileName);
        File.Copy(archive, file);
        if (supplemental == null)
        {
            var digest = ContentHash(file);
            File.WriteAllText(file + ".sha512", digest);
            Write(Combine(destination, ".nupkg.metadata"), new { version = 2, contentHash = digest, source = GetDirectoryName(archive) });
        }
        return row;
    }

    // Signed inventories delegate ordinary package extraction and validation to Restore.
    static double ExpandRaw(string raw)
    {
        var watch = Stopwatch.StartNew();
        var native = File.Exists(Combine(raw, "nuget.lock.json"));
        HashSet<string> sdks = [];
        if (native && Read(Combine(raw, "global.json"))["msbuild-sdks"] is JsonObject declarations)
            foreach (var (name, version) in declarations) sdks.Add($"{name}.{version}.nupkg".ToLowerInvariant());
        foreach (var path in Directory.EnumerateFiles(Combine(raw, ".package-source"), "*.nupkg").Order(StringComparer.Ordinal))
            if (!native || sdks.Contains(GetFileName(path))) Expand(path, Combine(raw, ".nuget"));
        return watch.Elapsed.TotalSeconds;
    }

    static ProcessStartInfo EnvironmentFor(ProcessStartInfo info, string? raw = null)
    {
        info.Environment["DOTNET_ROOT"] = Sdk;
        info.Environment["DOTNET_HOST_PATH"] = Dotnet;
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment.Remove("RULES_MSBUILD_GRAPH_PROFILE");
        if (raw != null)
        {
            info.Environment["NUGET_PACKAGES"] = Combine(raw, ".nuget");
            info.Environment["USE_BAZEL_VERSION"] = Version;
        }
        return info;
    }

    static ProcessStartInfo Driver(string directory, string cwd)
    {
        Directory.CreateDirectory(directory);
        File.Copy(Combine(Upstream, "RuntimeRawGraph.cs.txt"), Combine(directory, "Program.cs"));
        File.Copy(Combine(Upstream, "RuntimeRawGraph.csproj.txt"), Combine(directory, "Raw.csproj"));
        return Start(cwd, Dotnet, "build", Combine(directory, "Raw.csproj"), "-c", "Release", "-p:UseSharedCompilation=false", "-p:NuGetAudit=false");
    }

    static IEnumerable<string> RootProperties(JsonObject contract, string entry)
    {
        Dictionary<string, string> options = new(StringComparer.OrdinalIgnoreCase);
        void Merge(JsonObject properties)
        {
            foreach (var (key, value) in properties)
                if (!key.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase)) options[key] = $"-p:{key}={value}";
        }
        Merge(contract["Properties"]!.AsObject());
        if (contract["EntryProperties"]?[entry] is JsonObject overrides) Merge(overrides);
        return options.Values;
    }

    sealed class RawBuild(string raw, string scratch, JsonObject contract)
    {
        internal string ConfigPath { get; } = Directory.GetFiles(raw).SingleOrDefault(p => GetFileName(p).Equals("nuget.config", StringComparison.OrdinalIgnoreCase))
            ?? Combine(raw, "NuGet.Config");
        internal ProcessStartInfo Command(params string[] args) =>
            Start(raw, "bash", [Combine(Upstream, "runtime_raw.sh"), Sdk, raw, scratch, .. args]);
        internal ProcessStartInfo Graph(params string[] args) =>
            Command([Stable + "/.qualification/Raw.dll", Stable, Stable + "/" + GraphContract, .. args]);
        internal ProcessStartInfo Restore(string entry, bool benchmark)
        {
            List<string> args = ["restore", Stable + "/" + entry, "--configfile", Stable + "/" + GetFileName(ConfigPath),
                "--source", Stable + "/.package-source", "--packages", Stable + "/.nuget", "-p:NuGetAudit=false"];
            if (benchmark) args.AddRange(["-p:RestoreFallbackFolders=", "-p:RestoreAdditionalProjectSources=", "-p:RestoreAdditionalProjectFallbackFolders="]);
            args.Add(BundledVersions(contract));
            if (File.Exists(Combine(raw, "nuget.lock.json"))) args.Add("-p:RestoreLockedMode=true");
            args.AddRange(RootProperties(contract, entry));
            return Command(args.ToArray());
        }
        internal ProcessStartInfo Build(params string[] extra) => Entries(contract).Length > 1 ? Graph(["build", .. extra]) :
            Command(["msbuild", Stable + "/" + contract.Text("Entry"), "-graphBuild", "-m:4", "-t:Build", "-nologo",
                "-p:UseSharedCompilation=false", BundledVersions(contract), "-p:PathMap=" + Stable + "=/_/workspace%2C" + StableSdk + "=/_/sdk",
                .. contract["Properties"]!.AsObject().Select(p => $"-p:{p.Key}={p.Value}"), .. extra]);
    }

    static object ModeCounts(JsonObject graph, JsonObject raw)
    {
        static object Count(JsonObject tree) => tree.GroupBy(p => "0o" + Convert.ToString((int)p.Value!["mode"]!, 8))
            .ToDictionary(g => g.Key, g => g.Count());
        return new { graph = Count(graph), raw = Count(raw) };
    }

    static Dictionary<string, object> Differences(JsonObject graph, JsonObject raw) =>
        graph.Select(p => p.Key).Union(raw.Select(p => p.Key)).Order(StringComparer.Ordinal)
            .Where(key => !JsonNode.DeepEquals(graph[key]?["sha256"], raw[key]?["sha256"]))
            .ToDictionary(key => key, key => (object)new { graph = graph[key], raw = raw[key] });

    static HashSet<string> SourceInputs(JsonObject contract)
    {
        var declared = contract.Strings("SharedInputs").ToHashSet();
        foreach (var (_, project) in contract["Projects"]!.AsObject())
        {
            declared.UnionWith(project!.Strings("Inputs"));
            foreach (var variant in Variants(project!)) declared.UnionWith(variant.Strings("Inputs"));
        }
        return declared;
    }
}
