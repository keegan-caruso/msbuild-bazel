internal sealed partial class Qualification
{
    private static string Source => Combine(Rules, "msbuild/source_sdk");
    private static string Revision => (string)Read(Combine(Source, "pin-linux-arm64-11.json"))["sourceRevision"]!;

    private const string ReleaseSdkVersion = "11.0.101";
    private const string SourceSdkVersion = "11.0.101";
    private const string RetainedArchiveSdkVersion = "11.0.100";
    private static string RuntimeVersion(string sdkVersion) => sdkVersion == RetainedArchiveSdkVersion ? "11.0.0" : "11.0.1";
    private const string VmrArchiveSha256 = "993765849ca1f97d64ca1a157b34158b37dc75facff43d41707365dc8724ec85";
    private static string ArchiveSdkVersion(string archive) => Digest(archive) == VmrArchiveSha256 ? RetainedArchiveSdkVersion : ReleaseSdkVersion;

    private JsonNode ArchiveSdk(string root, string archive, bool managed, bool core = false, bool lean = false)
    {
        var mac = (string)Read(Combine(Rules, "scripts/toolchains.json"))["dotnet"]!["platforms"]!["osx-arm64"]!["sha256"]!;
        var staged = Combine(root, "sdk.tar.gz");
        File.Copy(archive, staged);
        string sha = Digest(staged);
        Require(sha == mac || sha == VmrArchiveSha256, "Expected the pinned macOS ARM64 release or retained Ubuntu ARM64 VMR archive");
        string rid = sha == mac ? "osx-arm64" : "linux-arm64";
        string sdkVersion = sha == mac ? ReleaseSdkVersion : RetainedArchiveSdkVersion;
        string runtimeVersion = RuntimeVersion(sdkVersion);
        Require(!lean || (core && sha == mac), "Lean layout requires the pinned macOS Core SDK");
        Require(!core || managed, "Core SDK requires a split managed layout");
        File.Copy(Combine(Source, "source_action.bzl"), Combine(root, "source_action.bzl"));
        string module = Combine(root, "MODULE.bazel");
        File.WriteAllText(module, File.ReadAllText(module).Split("dotnet = use_extension")[0] + """
            bazel_dep(name="platforms",version="1.1.0")
            register_toolchains("//:built_registered","//:built_native_runtime_registered","//:built_runtime_registered")

            """);
        string options = core ? ",split_frameworks=True" : "";
        if (managed)
        {
            // Preserve the release archive's explicit directory inventory.
            var names = Run(root, ["-tzf", staged], executable: "tar").Output.Split('\n')
                .Select(name => name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name).ToArray();
            string[] Children(string prefix, bool dirs) => [.. names.Where(n => n.StartsWith(prefix, StringComparison.Ordinal)
                    && n != prefix && n.EndsWith('/') == dirs)
                .Select(n => n[prefix.Length..].TrimEnd('/')).Where(n => !n.Contains('/')).Order(StringComparer.Ordinal)];
            string sdk = $"sdk/{sdkVersion}/";
            var packs = Children("packs/", true);
            var aot = packs.Where(p => p.Contains(".Runtime.NativeAOT.") || p.EndsWith(".ILCompiler", StringComparison.Ordinal));
            options += $""",managed_only=True,sdk_version="{sdkVersion}",sdk_files={Literal(Children(sdk, false))},sdk_directories={Literal(Children(sdk, true))},pack_names={Literal(packs)},native_aot_packs={Literal(aot)}""";
            if (sha == mac) options += ",keep_dotnet_tools=True";
            if (lean)
            {
                string format = sdk + "DotnetTools/dotnet-format/";
                var skipped = Children(format, true).Union(Children(format, false)).Except(["BuildHost-net472", "Microsoft.CodeAnalysis.VisualBasic.dll"]);
                options += ",lean_format_exclusions=" + Literal(skipped.Order(StringComparer.Ordinal));
            }
        }
        string files = core ? ":core" : ":layout";
        using var build = File.AppendText(Combine(root, "BUILD.bazel"));
        build.WriteLine("""load(":source_action.bzl","sdk_layout")""");
        build.WriteLine("""load("@rules_msbuild//msbuild:sdk.bzl","msbuild_sdk")""");
        build.WriteLine($"""sdk_layout(name="layout",archive="sdk.tar.gz"{options})""");
        build.WriteLine("""filegroup(name="dotnet",srcs=[":layout"],output_group="dotnet")""");
        if (core) build.WriteLine("""filegroup(name="core",srcs=[":layout"],output_group="core")""");
        build.WriteLine($"""msbuild_sdk(name="built",share_native_runtime=True,dotnet=":dotnet",files=["{files}"],{(lean ? "reuse_sdk_assemblies=True," : "")}sdk_version="{sdkVersion}",runtime_version="{runtimeVersion}",runtime_identifier="{rid}")""");
        return JsonSerializer.SerializeToNode(new { archiveSha256 = sha, rid, managedOnly = managed })!;
    }

    private static readonly string[] ProducerFiles = ["native.tar", "bootstrap.tar", "bwrap", "Driver.csproj", "Driver.cs",
        "source_action.bzl", "runtime_strip.bzl", "App.csproj", "App.cs", "app-contract.json"];

    private static JsonNode SourceSdk(string root, string seed)
    {
        var acquisition = Read(Combine(seed, "acquisition.json"));
        Require((string?)acquisition["sourceRevision"] == Revision && (string?)acquisition["platform"] == "linux-arm64",
            "Expected a prepared .NET 11 ARM64 producer");
        var module = File.ReadAllText(Combine(seed, "MODULE.bazel"));
        Require(module.Contains("path=" + Literal(Rules) + ")"), "Prepare the producer from the same rules checkout");
        List<string> sources = [.. ProducerFiles];
        if (acquisition["components"] is { } components)
        {
            sources.Add("component_action.bzl");
            var repositories = components is JsonObject map ? map.Select(x => x.Key) : components.Deserialize<string[]>()!;
            foreach (string repo in repositories)
            {
                Require(repo.Length > 0 && GetFileName(repo) == repo && !repo.Contains('\\'), "Unsafe SDK component name");
                sources.AddRange([$"component_{repo}.sh", $"component_{repo}.tar"]);
            }
        }
        else sources.Add("sources.tar");
        foreach (var file in sources)
            File.CreateSymbolicLink(Combine(root, file), Resolved(Combine(seed, file)));
        foreach (var file in new[] { "MODULE.bazel.lock", "sdk_zstd.py", "sdk_declarations.bzl" })
            if (File.Exists(Combine(seed, file))) File.Copy(Combine(seed, file), Combine(root, file));
        File.WriteAllText(Combine(root, "MODULE.bazel"), module);
        var build = Combine(root, "BUILD.bazel");
        File.WriteAllText(build, File.ReadAllText(Combine(seed, "BUILD.bazel")) + "\n" + File.ReadAllText(build));
        return acquisition;
    }

    // Do not charge symlinked directory contents or duplicate the targets of file links.
    private static long Bytes(params IEnumerable<string> paths)
    {
        long Size(DirectoryInfo root, bool top)
        {
            long bytes = 0;
            foreach (var entry in root.EnumerateFileSystemInfos())
            {
                if (top && entry.Name is "report.json" or "report.binlog") continue;
                if (entry is DirectoryInfo directory)
                {
                    if (directory.LinkTarget == null) bytes += Size(directory, false);
                }
                else if (entry is FileInfo file && file.Exists)
                    bytes += file.LinkTarget is string link ? Encoding.UTF8.GetByteCount(link) : file.Length;
            }
            return bytes;
        }
        return paths.Sum(path => Size(new DirectoryInfo(path), true));
    }

    private static JsonNode Inputs(string root, JsonNode graph)
    {
        foreach (var name in new[] { ".nuget", ".package-source", ".graph-refs" })
            Require(!Path.Exists(Combine(root, name)), "Generated state escaped the sandbox: " + name);
        var folders = graph["projects"]!.AsArray().Select(p => GetDirectoryName(Combine(root, (string)p!["path"]!))!).Distinct();
        var files = folders.SelectMany(f => Directory.EnumerateFileSystemEntries(f, "*", SearchOption.AllDirectories)).Prepend(Combine(root, "global.json"));
        return JsonSerializer.SerializeToNode(files.ToDictionary(p => p, p => File.Exists(p) ? Digest(p) : null))!;
    }

    private static (string, int)[] Cases(int[] sizes)
    {
        int total = sizes.Sum() + 2 * sizes.Length;
        return [("seed", total), ("noop", total), ("Leaf1", total + 1), ("Leaf0", total + 1 + sizes.Length), ("Leaf1-api", total + 1 + sizes.Length)];
    }

    private void CheckRunfiles(string root, string sdk, string output, string value, Dictionary<string, string> hashes, bool archive)
    {
        foreach (string target in new[] { "native_binary", "native_test" })
        {
            string runfiles = Combine(output, target + ".runfiles/_main");
            if (archive)
            {
                var host = Combine(runfiles, "layout");
                Require(Directory.GetFileSystemEntries(host).Select(GetFileName).ToHashSet().SetEquals(["dotnet", "host", "shared"])
                    && Run(root, [Combine(host, "dotnet"), "-ef", Combine(sdk, "dotnet")], executable: "test").Status == 0,
                    "Unexpected runfiles host");
            }
            string app = Combine(runfiles, target + ".app");
            Require(!Path.Exists(Combine(output, target + ".runtime")) && new FileInfo(Combine(output, target + ".app/Leaf0.dll")).LinkTarget != null
                && File.ReadAllText(Combine(app, "data/message.txt")) == "content", "Invalid native application runfiles");
            foreach (var (file, digest) in hashes)
            {
                string path = Combine(app, file);
                Require(new FileInfo(path).LinkTarget != null && Digest(path) == digest, path);
            }
            Require(Run(root, [], executable: Combine(output, target)).Output.Trim() == value, target);
        }
    }
}
