using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.IO.Path;
using static RulesMSBuild.ProjectSync.StarlarkLiteral;

internal static partial class Preparation
{
    const string SyncSources = "srcs=glob([\"**\"],exclude=['BUILD.bazel', 'MODULE.bazel', 'MODULE.bazel.lock', 'graph.generated.json', 'graph.generated.bzl', '.git/**', '.tools/**', '.cache/**', '.nuget/**', '.package-source/**', '.cli/**', 'bazel-*/**', '**/bin/**', '**/obj/**', 'artifacts/**', 'jit-public.json', 'source-products.tar.gz'],allow_empty=False)";
    const string Nuget = """
        nuget=use_extension("@rules_msbuild//msbuild:nuget.bzl","nuget")
        nuget.lock(name="nuget",lockfile="//:nuget.lock.json")
        use_repo(nuget,"nuget")

        """;
    static string Module(string architecture) => $"""
        module(name="runtime_downloaded_workflow")
        bazel_dep(name="rules_msbuild",version="0.0.0")
        local_path_override(module_name="rules_msbuild",path={Serialize(Root)})
        dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")
        dotnet.sdk(name="dotnet",version="{SdkVersion}",platforms=["linux-{architecture}"],metadata_urls=[{Serialize(new Uri(Combine(Root, "tests/integration/sdk-" + SdkVersion + ".metadata.json")).AbsoluteUri)}])
        use_repo(dotnet,"dotnet")
        register_toolchains("@dotnet//:all")

        """;

    static (string[] Entries, JsonObject Overrides, int? Compiled) Roots(string slice)
    {
        if (slice == "runtime-product")
            return ([Traversal], new JsonObject { [Traversal] = new JsonObject { ["TargetFramework"] = "net10.0-linux" } }, null);
        var edit = Read(Combine(Upstream, slice == "runtime-suites" ? "runtime_source_host_edit.json" : "runtime_loaded_common_edit.json"));
        var entries = Strings(edit["entries"]);
        var frameworks = new Dictionary<string, string>();
        foreach (var row in Selection()["slices"]!.AsArray())
        {
            foreach (var entry in row!["entries"]!.AsArray())
            {
                string project = entry is JsonObject ? entry["project"]!.ToString() : entry!.ToString();
                string framework = (entry is JsonObject ? entry : row)["framework"]!.ToString();
                if (!entries.Contains(project))
                    continue;
                Require(!frameworks.TryGetValue(project, out string? old) || old == framework, "Conflicting frameworks: " + project);
                frameworks[project] = framework;
            }
        }
        Require(entries.ToHashSet().SetEquals(frameworks.Keys), "Missing runtime framework selection");
        var overrides = new JsonObject();
        foreach (var (project, framework) in frameworks)
            if (framework != "net10.0")
                overrides[project] = new JsonObject { ["TargetFramework"] = framework };
        return (entries, overrides, (int)edit["compiled"]!);
    }

    static void Downloaded(List<string> args)
    {
        string architecture = Option(args, "--architecture") ?? "arm64";
        string slice = Option(args, "--slice") ?? "loaded-common";
        string? dist = Option(args, "--distdir"), cache = Option(args, "--nuget-http-cache");
        bool resume = args.Remove("--resume"), product = slice == "runtime-product";
        if (args.FirstOrDefault(arg => arg.StartsWith("--")) is { } unexpected)
            throw new ArgumentException("unrecognized arguments: " + unexpected);
        Require(args.Count == 2 && architecture is "arm64" or "x64" && slice is "loaded-common" or "runtime-suites" or "runtime-product",
            "Expected downloaded SOURCE_ARCHIVE OUTPUT [--slice NAME] [--architecture ARCH]");
        Require(!product || !string.IsNullOrWhiteSpace(dist), "The full product requires --distdir for offline framework selection");
        Require(OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == (architecture == "x64" ? Architecture.X64 : Architecture.Arm64),
            "Expected native Linux " + architecture);
        var (entries, overrides, compiled) = Roots(slice);
        string output = GetFullPath(args[1]), source = Combine(output, "source");
        PrepareSource(args[0], output, source, resume);
        var mapping = ExpandContract("linux-" + architecture, true, true);
        if (overrides.Count > 0)
            mapping["entryProperties"] = overrides;
        string mappingPath = Combine(source, "mappings.json");
        Write(mappingPath, mapping);

        string module = Module(architecture);
        string update = $"""
            load("@rules_msbuild//msbuild:sync.bzl","msbuild_nuget_update","msbuild_sync")
            entries=[{string.Join(", ", entries.Select(entry => Serialize(entry)))}]
            msbuild_nuget_update(name="update_packages",projects=entries,framework="net10.0",mappings="mappings.json")

            """;
        string sync = $"msbuild_sync(name=\"sync\",projects=entries,framework=\"net10.0\",mappings=\"mappings.json\",package_lock=\"@nuget//:packages\",package_build=True,resolve_references=True,{SyncSources})\n";
        string modulePath = Combine(source, "MODULE.bazel"), build = Combine(source, "BUILD.bazel");
        if (resume)
        {
            string existing = File.ReadAllText(modulePath);
            Require((existing == module || existing == module + Nuget) && File.ReadAllText(build).StartsWith(update), "Unexpected retained declarations");
        }
        File.WriteAllText(modulePath, module);
        File.WriteAllText(build, update);
        ProcessStartInfo Bazel(params string[] command) => RecoveryTools.Bazel(Root, source, ["--output_base=" + Combine(output, "sync-bazel"), .. command]);
        var rows = new List<object>();

        void Execute(string label, string target, bool check = false)
        {
            var timer = Stopwatch.StartNew();
            string trace = Combine(output, label + ".actions.json");
            List<string> command = ["run", target];
            if (Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_REPOSITORY_CACHE") is { Length: > 0 } repository)
                command.Add("--repository_cache=" + repository);
            command.Add("--execution_log_json_file=" + trace);
            List<string> extra = check ? ["--check"] : [];
            if (target == "//:update_packages")
            {
                if (cache != null)
                    extra.AddRange(["--http-cache", GetFullPath(cache)]);
                if (dist != null)
                    extra.AddRange(["--distdir", GetFullPath(dist)]);
            }
            if (extra.Count > 0)
                command.AddRange(["--", .. extra]);
            RunProcess(Bazel(command.ToArray()), Combine(output, label + ".log"));
            timer.Stop();
            if (label == "sync-check")
                Require(!RecoveryTools.GraphActions(trace, "MSBuildSyncPrepare").Any(), "Unchanged sync/check repeated qualification");
            rows.Add(new { command = target + (check ? " -- --check" : ""), seconds = timer.Elapsed.TotalSeconds });
            Console.WriteLine(JsonSerializer.Serialize(rows[^1]));
        }

        try
        {
            if (!resume)
                Execute("update", "//:update_packages");
            Execute("update-check", "//:update_packages", true);
            File.WriteAllText(modulePath, module + Nuget);
            File.WriteAllText(build, update + sync);
            if (product)
            {
                string buildMapping = Combine(source, "sync-mappings.json");
                File.Copy(mappingPath, buildMapping, true);
                (entries, overrides) = Inventory(source, GetFullPath(dist!), SdkRoot, Combine(output, "runtime-product.json"), buildMapping, output, architecture);
                sync = $"msbuild_sync(name=\"sync\",projects={Serialize(entries)},mappings=\"sync-mappings.json\",package_lock=\"@nuget//:packages\",package_build=True,resolve_references=True,{SyncSources})\n";
                File.WriteAllText(build, update + sync);
            }
            Execute("sync", "//:sync");
            Execute("sync-check", "//:sync", true);
            var contract = Read(Combine(source, "graph.generated.json"));
            var variants = VariantsOfGraph(contract).ToArray();
            int compilations = variants.Count(Compiles);
            Require(Strings(contract["Entries"]).SequenceEqual(entries) &&
                JsonNode.DeepEquals(contract["EntryProperties"] ?? new JsonObject(), overrides), "Unexpected sync entries");
            Require(compiled == null || compiled == compilations, "Unexpected reviewed compilation scope");
            var manifest = Read(Combine(source, "nuget.lock.json"));
            var paths = Inputs(contract, variants, product ? manifest : null);
            string workspace = Combine(output, "workspace");
            CopyWorkspace(source, workspace, paths, product, module + Nuget);

            string execution = RunProcess(Bazel("info", "execution_root")).Trim();
            var archives = RunProcess(Bazel("cquery", "@nuget//:archives", "--output=files")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var packages = manifest["packages"]!.AsArray();
            var expected = packages.ToDictionary(p => $"{p!["id"]}.{p["version"]}.nupkg".ToLowerInvariant(), p => p!["sha256"]!.ToString());
            Require(expected.Keys.ToHashSet().SetEquals(archives.Select(path => GetFileName(path))), "Unexpected NuGet archive selection");
            string feed = Combine(workspace, ".package-source");
            Directory.CreateDirectory(feed);
            foreach (var archive in archives)
            {
                var path = Combine(execution, archive);
                Require(Digest(path) == expected[GetFileName(path)], "NuGet archive digest differs: " + archive);
                File.Copy(path, Combine(feed, GetFileName(path)), true);
            }
            File.Copy(Combine(source, "MODULE.bazel.lock"), Combine(workspace, "MODULE.bazel.lock"));
            var summary = new
            {
                resumed = resume, commit = Commit, sourceSha256 = SourceSha256, sdk = SdkVersion, slice, entries,
                configurations = variants.Length, compilations, archives = packages.Count, nativeLocks = manifest["lockFiles"]!.AsArray().Count,
                inputs = paths.Count, commands = rows,
            };
            Write(Combine(output, "summary.json"), summary);
            Console.WriteLine(JsonSerializer.Serialize(summary));
        }
        finally { RunProcess(Bazel("shutdown"), check: false); }
    }

    static IEnumerable<JsonNode> VariantsOfGraph(JsonObject contract)
    {
        foreach (var pair in contract["Projects"]!.AsObject())
            if (pair.Value!["Configurations"] is JsonArray { Count: > 0 } configs)
            {
                foreach (var config in configs)
                    yield return config!;
            }
            else
                yield return pair.Value!;
    }

    static bool Compiles(JsonNode node) => node["OutputDirectories"]!.AsArray().Count != 0 || node["OutputFiles"] is JsonArray { Count: > 0 };

    static HashSet<string> Inputs(JsonNode contract, JsonNode[] variants, JsonNode? productManifest = null)
    {
        HashSet<string> paths = [.. Strings(contract["SharedInputs"]), .. contract["DefinitionDigests"]!.AsObject().Select(pair => pair.Key),
            .. Strings(contract["Restore"]!["Inputs"]), .. variants.SelectMany(v => Strings(v["Inputs"]))];
        // Sync starts at the selected producers. Lock export also needs the traversal project.
        if (productManifest != null)
            paths.UnionWith(Strings(productManifest["lockFiles"]));
        return paths;
    }

    static void CopyWorkspace(string source, string workspace, HashSet<string> paths, bool product, string module)
    {
        Require(!Directory.Exists(workspace), "Expected fresh consumer workspace");
        Directory.CreateDirectory(workspace);
        foreach (string path in paths.Order(StringComparer.Ordinal))
        {
            var input = CheckedInput(source, path);
            var destination = Combine(workspace, path);
            Directory.CreateDirectory(GetDirectoryName(destination)!);
            File.Copy(input, destination);
        }
        foreach (string name in new[] { "graph.generated.json", "graph.generated.bzl", "nuget.lock.json", "mappings.json", "NuGet.config" })
            File.Copy(Combine(source, name), Combine(workspace, name), true);
        if (product)
        {
            File.Copy(Combine(source, "../runtime-product.json"), Combine(workspace, "runtime-product.json"));
            foreach (string name in new[] { "sync-mappings.json", "LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT" })
                File.Copy(Combine(source, name), Combine(workspace, name), true);
        }
        File.WriteAllText(Combine(workspace, "MODULE.bazel"), module);
        File.WriteAllText(Combine(workspace, "BUILD.bazel"), """
            alias(name="packages",actual="@nuget//:packages")
            load(":graph.generated.bzl","app_graph")
            app_graph(name="graph",retain_intermediates=True)
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_output")
            msbuild_graph_output(name="pipelines_assembly",graph=":graph",path="artifacts/bin/System.IO.Pipelines/Release/net10.0/System.IO.Pipelines.dll",visibility=["//visibility:public"])

            """);
    }

    static string CheckedInput(string root, string name)
    {
        Require(!IsPathRooted(name) && !name.Split('/').Contains(".."), "Unexpected input path: " + name);
        var path = root;
        foreach (string part in name.Split('/'))
        {
            path = Combine(path, part);
            Require(new FileInfo(path).LinkTarget == null, "Unexpected symlink: " + path);
        }
        Require(File.Exists(path), "Missing input: " + name);
        return path;
    }
}
