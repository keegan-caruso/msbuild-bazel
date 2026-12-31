using System.Security.Cryptography;

internal sealed partial class Qualification
{
    private const string Entry = "Entry/Entry.csproj";
    private static string Project(string name) => $"{name}/{name}.csproj";
    private static string[] Leaves(int first, int count) => [.. Enumerable.Range(first, count).Select(i => $"Leaf{i}")];

    private static Dictionary<string, List<string>> Groups(int[] sizes, string projectPrefix = "")
    {
        Dictionary<string, List<string>> groups = new() { ["entry"] = [projectPrefix + Entry], ["shared"] = [projectPrefix + Project("Leaf0")] };
        int first = 0;
        for (int i = 0; i < sizes.Length; i++)
        {
            groups[$"branch{i}"] = [projectPrefix + Project($"Middle{i}"), .. Leaves(first, sizes[i]).Where(x => x != "Leaf0").Select(name => projectPrefix + Project(name))];
            first += sizes[i];
        }
        return groups;
    }

    private static Dictionary<string, string> Copies(string name, IEnumerable<string> dependencies) =>
        (from dep in dependencies from ext in new[] { "dll", "pdb" } select $"{dep}.{ext}")
            .ToDictionary(file => $"{name}/bin/Release/net11.0/{file}", file => $"{GetFileNameWithoutExtension(file)}/bin/Release/net11.0/{file}");

    private void Generate(string root, int[] sizes, int kib, string rules, bool split = false, bool keep = false, string? incrementalPrefix = null, string sdkVersion = ReleaseSdkVersion)
    {
        Require(sizes.Length >= 2 && sizes.All(n => n > 0) && kib >= 0, "Invalid fan-out dimensions");
        Require(kib == 0 || Shake256.IsSupported, "Nonempty benchmark payloads require SHAKE256 support on Linux");
        Fresh(root);
        File.Copy(Combine(Rules, "global.json"), Combine(root, "global.json"));
        if (sdkVersion != ReleaseSdkVersion) Edit(Combine(root, "global.json"), ReleaseSdkVersion, sdkVersion);
        string projectRoot = Combine(root, incrementalPrefix ?? "");
        var projects = new Dictionary<string, object>();
        var closure = new Dictionary<string, string[]>();
        Dictionary<string, string[]> outputs = [], artifacts = [], copies = [];

        void Add(string name, string[] dependencies)
        {
            var directory = Directory.CreateDirectory(Combine(projectRoot, name)).FullName;
            var references = string.Concat(dependencies.Select(dep => $"""<ProjectReference Include="../{Project(dep)}" />"""));
            bool leaf = dependencies.Length == 0;
            if (leaf) references += """<EmbeddedResource Include="Payload.bin" />""";
            File.WriteAllText(Combine(projectRoot, Project(name)), $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup>{references}</ItemGroup></Project>""");
            var terms = string.Join(" + ", dependencies.Select(d => $"{d}.Value()").Prepend("1"));
            File.WriteAllText(Combine(directory, "Code.cs"), $"public static class {name} {{ public static int Value() => {terms}; }}\n");
            for (int i = 0; i < 5; i++)
                File.WriteAllText(Combine(directory, $"Part{i}.cs"), $"internal record {name}Part{i}(int Value);\n");
            // Incremental fixtures declare their own contracts and targets.
            if (incrementalPrefix != null) return;
            closure[name] = [.. dependencies.Union(dependencies.SelectMany(dep => closure[dep])).Order(StringComparer.Ordinal)];
            var bin = $"{name}/bin/Release/net11.0";
            var obj = $"{name}/obj/Release/net11.0";
            var files = Directory.GetFiles(directory).Select(path => $"{name}/{GetFileName(path)}").ToList();
            if (leaf) files.Add($"{name}/Payload.bin");
            var dependenciesToCopy = Copies(name, closure[name]);
            projects[Project(name)] = new
            {
                Inputs = files.Order(StringComparer.Ordinal), OutputDirectories = new[] { bin, obj },
                ReferenceBoundary = true, DependencyCopies = dependenciesToCopy
            };
            if (!split) return;
            var key = Project(name) + "|net11.0";
            outputs[key] = [bin, name + ".dll", "Library"];
            artifacts[key] = [$"{obj}/ref/{name}.dll", $"{bin}/{name}.pdb"];
            if (!keep && dependenciesToCopy.Count > 0) copies[bin] = [.. dependenciesToCopy.Values.Order(StringComparer.Ordinal)];
        }

        var leaves = Leaves(0, sizes.Sum());
        foreach (var leaf in leaves)
        {
            Add(leaf, []);
            byte[] payload = kib == 0 ? [] : Shake256.HashData(Encoding.UTF8.GetBytes(leaf), checked(kib * 1024));
            File.WriteAllBytes(Combine(projectRoot, leaf, "Payload.bin"), payload);
        }
        var middle = Enumerable.Range(0, sizes.Length).Select(i => $"Middle{i}").ToArray();
        int first = 0;
        for (int i = 0; i < sizes.Length; i++)
        {
            Add(middle[i], [.. new[] { "Leaf0" }.Union(Leaves(first, sizes[i]))]);
            first += sizes[i];
        }
        Add("Entry", middle);
        if (incrementalPrefix != null)
        {
            FanoutModule(root, rules);
            return;
        }
        Write(Combine(root, "contract.json"), new
        {
            Version = 1, Entry, SdkVersion = sdkVersion, Properties = new { Configuration = "Release", DisableTransitiveProjectReferences = "true" },
            SharedInputs = new[] { "global.json" }, Projects = projects
        });
        var extra = split ? $"split_outputs=True,project_outputs={Literal(outputs)},project_artifacts={Literal(artifacts)},runtime_copies={Literal(copies)}," : "";
        File.WriteAllText(Combine(root, "BUILD.bazel"), $"""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_output")
            msbuild_graph(name="graph",contract="contract.json",{extra}srcs=glob(["*/*.cs","*/*.csproj","*/*.bin"])+["global.json"])
            msbuild_graph_output(name="entry",graph=":graph",path="Entry/bin/Release/net11.0/Entry.dll")
            msbuild_graph_output(name="sibling",graph=":graph",path="{leaves[^1]}/bin/Release/net11.0/{leaves[^1]}.dll")

            """);
        var inputs = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(path => GetFileName(path) != "BUILD.bazel").ToArray();
        Console.WriteLine($"{projects.Count} projects, {inputs.Length} inputs including contract, {inputs.Sum(path => new FileInfo(path).Length)} bytes");
        FanoutModule(root, rules);
    }

    private static void FanoutModule(string root, string rules)
    {
        string platform = OperatingSystem.IsWindows() ? $",platforms=[{Literal(System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier)}]" : "";
        File.WriteAllText(Combine(root, "MODULE.bazel"), $"""
            module(name="graph_publication")
            bazel_dep(name="rules_msbuild",version="0.0.0")
            local_path_override(module_name="rules_msbuild",path={Literal(Resolved(rules).Replace('\\', '/'))})
            dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
            dotnet.sdk(name="dotnet",global_json="//:global.json"{platform})
            use_repo(dotnet, "dotnet")
            register_toolchains("@dotnet//:all")

            """);
    }

    private void Publish(Options options)
    {
        int width = options.Positive("width") ?? 8;
        int kib = int.Parse(options.Value("kib") ?? "1024");
        var rules = options.Value("rules") ?? Rules;
        bool split = options.Flag("split"), keep = options.Flag("keep-copies");
        Require(!keep || split, "--keep-copies requires --split");
        Generate(options.Paths(1)[0], Enumerable.Repeat(width, width).ToArray(), kib, rules, split, keep);
    }

    private const string Restricted = """platform(name="restricted", parents=["@platforms//host"], constraint_values=["@rules_msbuild//msbuild:restricted_ipc"])""";
    private static void Executable(string root, bool version)
    {
        Edit(Combine(root, Entry), "<PropertyGroup>", "<PropertyGroup><OutputType>Exe</OutputType><UseAppHost>false</UseAppHost>");
        File.WriteAllText(Combine(root, "Entry/Program.cs"), version
            ? "System.Console.WriteLine($\"{Entry.Value()} {System.Environment.Version}\");\n"
            : "System.Console.WriteLine(Entry.Value());\n");
    }

    private void Locked(Options options)
    {
        string archive = Required(options, "archive"), feed = Required(options, "feed"), inventory = Required(options, "inventory");
        int width = options.Positive("width") ?? 8, pairs = options.Positive("pairs") ?? 1;
        string group = options.Value("edit-group") ?? "branch";
        bool useStatic = options.Flag("static-restore"), infer = options.Flag("infer-references");
        bool core = options.Flag("core-sdk"), lean = options.Flag("lean-sdk");
        string root = options.Paths(1)[0];
        Require(!(core && lean) && group is "branch" or "leaf" or "pair" && Directory.Exists(feed), "Invalid locked fixture options or feed");
        var sizes = Enumerable.Repeat(width, width).ToArray();
        Generate(root, sizes, 64, Rules, sdkVersion: ArchiveSdkVersion(archive));
        var build = Combine(root, "BUILD.bazel");
        File.WriteAllText(build, "");
        ArchiveSdk(root, archive, true, core || lean, lean);
        LockFanout(root, feed, inventory);
        Write(Combine(root, "mappings.json"), Mappings(true, useStatic ? "true" : null));
        File.AppendAllText(build, $"""
            load("@rules_msbuild//msbuild/testing:defs.bzl", "msbuild_sync")
            {Restricted}
            msbuild_sync(name="sync", projects=["Entry/Entry.csproj"], mappings="mappings.json",
                         srcs=glob(["Entry/*","Leaf*/*","Middle*/*","global.json"]), package_lock="@nuget//:packages",
                         qualification="{(infer ? "inferred" : "auto")}")

            """);
        var groups = Groups(sizes);
        string[] active = group == "pair" ? [Project("Middle0"), Project("Leaf1")] : [Project("Leaf1")];
        if (group != "branch" && active.Length < groups["branch0"].Count)
        {
            groups["branch0"].RemoveAll(active.Contains);
            groups["active"] = [.. active];
        }
        using var targets = File.CreateText(Combine(root, "targets.bazel"));
        targets.WriteLine("""load(":graph.generated.bzl", "app_graph")""");
        targets.WriteLine("""app_graph(name="whole", cache_restore=True, split_outputs=True)""");
        // Keep each comparison tied to its intended build flag. Otherwise two
        // identically staged runs could be reported as staged versus direct.
        foreach (var name in new[] { "parts", "direct" })
        {
            var value = name == "direct" ? "true" : "false";
            targets.WriteLine($$"""config_setting(name="{{name}}_mode", flag_values={"@rules_msbuild//msbuild:sandbox_inputs":"{{value}}"})""");
            for (int i = 1; i <= pairs; i++)
                targets.WriteLine($$"""app_graph(name="{{name}}{{(i == 1 ? "" : i)}}", cache_restore=True, partitions={{Literal(groups)}}, env=select({":{{name}}_mode": {} }, no_match_error="Set --@rules_msbuild//msbuild:sandbox_inputs={{value}}"))""");
        }
    }

    private const string IcedSha256 = "ebfe44e6fe66a921bbca2136cc750285965e0b8ecd4602f34050f8fbb6ea29a5";

    private void LockFanout(string root, string feed, string? inventory, string projectPrefix = "")
    {
        string manifest = Combine(root, "nuget.lock.json");
        string projectRoot = Combine(root, projectPrefix);
        if (inventory != null) File.Copy(inventory, manifest);
        else Require(Digest(Combine(feed, "iced.1.17.0.nupkg")) == IcedSha256, "Expected the pinned Iced 1.17.0 archive");
        File.AppendAllText(Combine(root, "MODULE.bazel"), """
            nuget = use_extension("@rules_msbuild//msbuild:extensions.bzl", "nuget")
            nuget.lock(name="nuget", lockfile="//:nuget.lock.json")
            use_repo(nuget,"nuget")

            """);
        Edit(Combine(projectRoot, Project("Leaf1")), "</ItemGroup>", """<PackageReference Include="Iced" Version="1.17.0"/></ItemGroup>""");
        File.AppendAllText(Combine(projectRoot, "Leaf1/Code.cs"), "public class UsePackage {public static System.Type Data => typeof(Iced.Intel.Decoder);}\n");
        Executable(projectRoot, false);
        Dot(root, "restore", projectPrefix + Entry, "--source", feed, "--packages", Combine(root, ".cache/packages"), "--use-lock-file", "-m:1", "-p:NuGetAudit=false");
        foreach (var folder in Directory.GetDirectories(projectRoot).Select(d => Combine(d, "obj")).Where(Directory.Exists))
            Directory.Delete(folder, true);
        if (inventory == null)
            Write(manifest, new
            {
                generatedBy = "RulesMSBuild.NuGetUpdate",
                version = 1,
                sdkVersion = (string)Read(Combine(root, "global.json"))["sdk"]!["version"]!,
                projects = new[] { projectPrefix + Entry },
                configuration = "Release",
                lockFiles = Directory.GetFiles(root, "packages.lock.json", SearchOption.AllDirectories)
                    .Select(path => GetRelativePath(root, path).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray(),
                packages = new[] { new
                {
                    id = "Iced", version = "1.17.0", sha256 = IcedSha256,
                    archiveSha512 = "ZAS/VRiz16fHRHjt1WwsLxlMyt0c/eOufBPDMuRCd5uBe5l0Sq4Z3UxkAKIFBV7uffwWtDovl9D1IAqbxsl1SQ==",
                    urls = new[] { "https://api.nuget.org/v3-flatcontainer/iced/1.17.0/iced.1.17.0.nupkg" }
                } }
            });
    }

    private static JsonNode Mappings(bool executable, string? useStatic)
    {
        var properties = new JsonObject { ["DisableTransitiveProjectReferences"] = "true" };
        if (executable) properties["EnableSourceControlManagerQueries"] = "false";
        if (useStatic != null) properties["RestoreUseStaticGraphEvaluation"] = useStatic;
        return JsonSerializer.SerializeToNode(new { projectDefaults = new { referenceBoundary = true, properties } })!;
    }
}
