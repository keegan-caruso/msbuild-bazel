using static RulesMSBuild.ProjectSync.StarlarkLiteral;
using static RuntimePins;

internal static partial class Program
{
    static Dictionary<string, JsonNode> Slices()
    {
        var selection = Read(Combine(Repo, "tests/runtime/subset_slices.json"));
        Require(selection.Text("commit") == Commit, "Runtime slice revision changed");
        return selection["slices"]!.AsArray().Cast<JsonNode>().ToDictionary(s => s.Text("name"));
    }

    static IEnumerable<(string Project, string Framework)> Roots(JsonNode slice) =>
        slice["entries"]!.AsArray().Select(entry => entry is JsonObject item ?
            (item.Text("project"), item.Text("framework")) : (entry!.GetValue<string>(), slice.Text("framework")));

    static (string[] Entries, string Framework, JsonObject Properties) Selection(ParsedOptions options)
    {
        var slice = options.Get("--slice");
        var additional = options.Many("--also-slice");
        var framework = options.Get("--framework");
        var custom = options.Many("--entry");
        Require((slice == null || custom.Count == 0) && (slice != null || additional.Count == 0), "Choose explicit entries or reviewed slices");
        if (slice == null)
            return (custom.Count == 0 ? ["src/libraries/System.IO.Pipelines/src/System.IO.Pipelines.csproj"] : custom.ToArray(),
                framework ?? "net10.0", new JsonObject());
        var reviewed = Slices();
        string[] names = [slice, .. additional];
        Require(names.Distinct().Count() == names.Length, "Duplicate slice");
        Dictionary<string, string> roots = [];
        if (slice == "runtime-suites")
        {
            var entries = Read(Combine(Upstream, "runtime_source_host_edit.json")).Strings("entries");
            var inventory = reviewed.Values.SelectMany(Roots).ToLookup(pair => pair.Project, pair => pair.Framework);
            foreach (var project in entries) roots.Add(project, inventory[project].Distinct().Single());
        }
        foreach (var name in names.Skip(slice == "runtime-suites" ? 1 : 0))
        {
            Require(reviewed.TryGetValue(name, out var item) && item["entries"]!.AsArray().Count > 0, "Choose a nonempty slice: " + name);
            foreach (var path in item.Strings("removeRoots")) roots.Remove(path);
            foreach (var (project, tfm) in Roots(item))
            {
                Require(!roots.TryGetValue(project, out var old) || old == tfm, "Conflicting frameworks for " + project);
                roots[project] = tfm;
            }
        }
        Require(framework == null || roots.Values.All(tfm => tfm == framework), "Override must match every reviewed framework");
        framework ??= slice == "runtime-suites" ? "net10.0" : reviewed[slice].Text("framework");
        var properties = new JsonObject();
        foreach (var (project, tfm) in roots)
            if (tfm != framework) properties[project] = new JsonObject { ["TargetFramework"] = tfm };
        return (roots.Keys.ToArray(), framework, properties);
    }

    static string PackageDeclaration(string root, string archive, string label, string id, string version)
    {
        var file = Combine(root, archive);
        return $"msbuild_nuget_package(name={Serialize(label)},package_id={Serialize(id)},version={Serialize(version)}," +
               $"archive={Serialize(archive)},archive_sha256={Serialize(Digest(file))},content_hash={Serialize(ContentHash(file))})";
    }

    static JsonObject SupplementalPackages()
    {
        var packages = new JsonObject();
        foreach (var (name, pin) in Read(Combine(Upstream, "runtime_supplemental_packages.json")))
        {
            string url = (string?)pin!["url"] ?? $"https://api.nuget.org/v3-flatcontainer/{name}/{name.Replace('/', '.')}.nupkg";
            packages[name] = new JsonObject { ["sha256"] = pin.Text("sha256"), ["url"] = url, ["reason"] = pin.Text("reason") };
        }
        return packages;
    }

    static void Prepare(ParsedOptions options)
    {
        var args = options.Arguments(3);
        var output = Absolute(args[2]);
        var slice = options.Get("--slice");
        var resolve = options.Has("--resolve-references");
        var bindings = options.Get("--reference-bindings");
        var preparedRestore = options.Has("--prepared-restore");
        Require(bindings == null || !resolve && slice == "runtime-suites", "Use reviewed bindings only with runtime-suites and without --resolve-references");
        var (entries, framework, entryProperties) = Selection(options);
        LinuxArm64();
        var source = ExtractSource(args[0], output, "source");
        var packages = Combine(output, "packages");
        var supplemental = SupplementalPackages();
        var rows = Directory.GetFiles(args[1], "*.nupkg").Where(path => !GetFileName(path).StartsWith("._", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Select(file => Expand(file, packages, supplemental)).ToArray();
        Require(rows.Length > 0, "Explicit offline package archives are required");
        var inputs = Combine(output, "inputs.json");
        Write(inputs, new { Inputs = Array.Empty<string>(), Packages = rows, PackageLock = "//:packages" });
        var mapping = Combine(output, "mapping.json");
        List<string> command = ["scripts/managed.sh", "tests/runtime/Preparation/Preparation.csproj", "contract", mapping, "--platform", "linux-arm64"];
        if (preparedRestore) command.Add("--prepared-restore");
        if (bindings != null) command.AddRange(["--reference-bindings", Absolute(bindings)]);
        if (resolve) command.Add("--resolve-references");
        Run(Start(Repo, "bash", command.ToArray()), Combine(output, "contract.log"));
        if (entryProperties.Count > 0)
        {
            var reviewed = Read(mapping);
            reviewed["entryProperties"] = entryProperties;
            Write(mapping, reviewed);
        }
        var sync = Start(Repo, Dotnet, [Combine(Repo, "tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll"), source,
            Combine(Sdk, "sdk", SdkVersion), .. entries, "--framework", framework, "--package-build", "--inputs", inputs,
            "--runfiles", packages, "--mappings", mapping]);
        if (resolve) sync.ArgumentList.Add("--resolve-references");
        Run(EnvironmentFor(sync), Combine(output, "sync.log"));
        var paths = SourceInputs(Read(Combine(source, GraphContract)));
        var workspace = Directory.CreateDirectory(Combine(output, "workspace")).FullName;
        foreach (var path in paths.Concat([GraphContract, Generated]).Distinct())
        {
            var target = Combine(workspace, path);
            var input = LocalFile(source, path);
            Directory.CreateDirectory(GetDirectoryName(target)!);
            File.Copy(input, target);
        }
        File.WriteAllText(Combine(workspace, "MODULE.bazel"), WorkspaceFixtures.SdkModule("runtime_graph", Serialize(Repo),
            """dotnet.sdk(name="dotnet",global_json="@rules_msbuild//:global.json")"""));
        List<string> build = ["load(\"@rules_msbuild//msbuild:defs.bzl\",\"msbuild_nuget_package\",\"msbuild_package_lock\")",
            "load(\":graph.generated.bzl\",\"app_graph\")"];
        List<string> labels = [];
        Directory.CreateDirectory(Combine(workspace, ".package-source"));
        foreach (var row in rows)
        {
            var file = ".package-source/" + row.FileName;
            File.Copy(Combine(packages, row.Runfile, row.FileName), Combine(workspace, file));
            var label = "package_" + labels.Count;
            labels.Add(":" + label);
            build.Add(PackageDeclaration(workspace, file, label, row.Id, row.Version));
        }
        build.Add($"msbuild_package_lock(name=\"packages\",packages={Serialize(labels)},allow_multiple_versions=True)");
        build.Add("app_graph(name=\"graph\",retain_intermediates=True)");
        File.WriteAllLines(Combine(workspace, "BUILD.bazel"), build);
        Write(Combine(output, "preparation.json"), new
        {
            commit = Commit, sourceSha256 = SourceSha256, platform = "linux-arm64", entry = entries[0], entries, framework,
            entryProperties, slice, additionalSlices = options.Many("--also-slice"), preparedRestore, inputs = paths.Count, archives = rows.Length, workspace,
        });
        Console.WriteLine(workspace);
    }
}
