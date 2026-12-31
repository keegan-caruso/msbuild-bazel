using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

public sealed class GraphPackagingOutputs : ToolFixture
{
    private void Json(string path, object value) => Write(path, JsonSerializer.Serialize(value));
    private string Invoke(string tool, bool success, params string[] args)
    {
        var result = Run(Dotnet, [tool, .. args]);
        Assert.True((result.Code == 0) == success, result.Stdout + result.Stderr);
        return result.Stdout + result.Stderr;
    }
    private void Manifest(object project, int version = 1, object? external = null, object? library = null)
    {
        var projects = new Dictionary<string, object> { ["App.csproj"] = project };
        if (library != null) projects["Library.csproj"] = library;
        Json("contract.json", new { Version = version, Entry = "App.csproj", SdkVersion,
            Properties = new { }, SharedInputs = Array.Empty<string>(), Projects = projects, ExternalProjects = external });
    }
    private void Populate(string staging, IEnumerable<string> files)
    {
        foreach (string path in files) Write(staging + "/workspace/" + path, path);
    }
    private string Publish(string staging, string output, string target = "Build", bool retain = false, string? plan = null, bool success = true)
    {
        void PublishGraph() => RulesMSBuild.GraphBuild.GraphPublication.Publish(new(
            PathOf("contract.json"), PathOf(staging), PathOf(output), target, retain, plan == null ? null : PathOf(plan)));
        if (!success) return Assert.Throws<InvalidDataException>(PublishGraph).Message;
        PublishGraph();
        return "";
    }
    private string[] Files(string path) => Directory.Exists(PathOf(path)) ? Directory.EnumerateFiles(PathOf(path), "*", SearchOption.AllDirectories)
        .Select(p => Path.GetRelativePath(PathOf(path), p).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray() : [];

    [Fact]
    public void ReleasedLauncherBorrowsOnlyItsOwnStagingDirectory()
    {
        const string staging = "out/.stage.random", root = staging + "/workspace";
        Write(root + "/Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Deterministic>false</Deterministic>
                <AssemblyName Condition="'$(Deterministic)' != 'true'">Unexpected</AssemblyName>
              </PropertyGroup>
            </Project>
            """);
        Write(root + "/Lib/Code.cs", "public class Lib {}");
        Invoke(Runner, true, PathOf(root), SelectedSdk, "Lib/Lib.csproj");
        File.Copy(PathOf(root + "/graph.generated.json"), PathOf("contract.json"));
        (int Code, string Stdout, string Stderr) Build(string declared = "out", string contract = "contract.json") =>
            Run(Dotnet, [GraphRunner, "action", Path.GetFullPath(PathOf(root)), PathOf(contract), Path.GetFullPath(PathOf(staging + "/report.json")),
                "Build", "--publish", PathOf("out"), "0"], env: new Dictionary<string, string?>
                {
                    ["RULES_MSBUILD_RELEASED_GRAPH_OUTPUT"] = PathOf(declared)
                });

        Assert.Contains("Unexpected released graph staging", Build("another").Stderr);
        Write("out/.stage/occupied", "other action");
        Assert.NotEqual(0, Build().Code);
        Assert.Equal("other action", Read("out/.stage/occupied"));
        Directory.Move(PathOf("out/.stage"), PathOf("occupied"));
        Assert.NotEqual(0, Build(contract: "missing.json").Code);
        Assert.False(Directory.Exists(PathOf("out/.stage")));
        Assert.True(File.Exists(PathOf(root + "/Lib/Code.cs")));
        var result = Build();
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        // Windows can present the workspace through a shorter directory alias.
        if (!OperatingSystem.IsWindows())
            Assert.Contains(".stage/workspace/Lib/bin/Release/net11.0/Lib.dll", result.Stdout.Replace('\\', '/'));
        Assert.True(File.Exists(PathOf("out/workspace/Lib/bin/Release/net11.0/Lib.dll")));
        Assert.True(Directory.Exists(PathOf(staging)));
        Assert.False(Directory.Exists(PathOf("out/.stage")));
    }

    [Fact]
    public void IsolatedPublicationSeparatesOnlyEvaluatedIntermediateRoots()
    {
        Manifest(new { Inputs = new[] { "App.csproj" }, OutputDirectories = new[] { "build/tmp", "obj/product" }, OutputFiles = new[] { "build/tmp/explicit.txt" } });
        string[] products = ["obj/product/App.dll", "build/tmp/ref/App.dll", "build/tmp/dist/App.dll", "build/tmp/explicit.txt"];
        Populate("staging", [.. products, "App.csproj", "build/tmp/state.cache"]);
        Json("staging/report.json", new { intermediates = new[] { new { Directory = "undeclared" } } });
        Assert.Contains("Undeclared graph intermediate directory", Publish("staging", "published", "Publish", true, success: false));
        Json("staging/report.json", new { intermediates = new[] { new { Directory = "build/tmp", Reference = "build/tmp/ref/App.dll", PublishDirectory = "build/tmp/dist" } } });
        Publish("staging", "published", "Publish", true);
        foreach (var (tree, expected) in new[] { ("workspace", products), ("intermediates", new[] { "build/tmp/state.cache" }) })
        {
            Assert.Equal(expected.Order(StringComparer.Ordinal), Files("published/" + tree));
            foreach (string path in expected) Assert.Equal(path, Read("published/" + tree + "/" + path));
        }
        Assert.True(File.Exists(PathOf("published/report.json")));
        Assert.True(File.Exists(PathOf("staging/workspace/App.csproj")));
    }

    [Theory]
    [InlineData("Pack", "pkg/App.nupkg")]
    [InlineData("Publish", "dist/App.dll")]
    [InlineData("Publish", "bin/publish/App.dll")]
    public void SplitPublicationRetainsTargetProducts(string target, string product)
    {
        string[] bin = ["bin"];
        Manifest(new
        {
            Inputs = Array.Empty<string>(), OutputDirectories = bin,
            Configurations = new[] { new
            {
                Properties = new { }, Inputs = Array.Empty<string>(), OutputDirectories = bin,
                PackOutputFiles = new[] { "pkg/App.nupkg" },
                PublishDirectory = product[..product.LastIndexOf('/')]
            } }
        });
        Populate("stage", ["bin/App.dll", product, "private.txt"]);
        Json("stage/report.json", new { });
        Json("plan.json", new { Files = new[] { "bin/App.dll" }, Directories = bin });
        Publish("stage", "out", target, plan: "plan.json");
        Assert.Equal("bin/App.dll", Read("out/files/bin/App.dll"));
        string tree = product.StartsWith("bin/", StringComparison.Ordinal) ? "extras" : "other";
        Assert.Equal(product, Read($"out/{tree}/{product}"));
        Assert.Equal("private.txt", Read("stage/workspace/private.txt"));
    }

    [Fact]
    public void SplitPublicationRejectsSourcesAndSeparatesAdditionalProducts()
    {
        Manifest(new { Inputs = new[] { "Code.cs" }, OutputDirectories = new[] { "bin", "obj" } });
        string[] files = ["bin/App.dll", "bin/App.pdb", "obj/ref/App.dll"];
        foreach (bool stale in new[] { true, false })
        {
            string staging = stale ? "stale" : "split", output = staging + "/published";
            Populate(staging, [.. files, "bin/data/config.json", "obj/cache", "Code.cs"]);
            Json(staging + "/report.json", new { intermediates = new[] { new { Directory = "obj", Reference = "obj/ref/App.dll" } } });
            Directory.CreateDirectory(PathOf(output + "/extras/bin"));
            Json("plan.json", new { Files = stale ? [.. files, "Code.cs"] : files, Directories = new[] { "bin" } });
            string result = Publish(staging, output, plan: "plan.json", success: !stale);
            if (stale)
            {
                Assert.Contains("Missing declared assembly product", result);
                Assert.False(File.Exists(PathOf(output + "/files/Code.cs")));
                continue;
            }
            foreach (string path in files) Assert.Equal(path, Read(output + "/files/" + path));
            Assert.Equal("bin/data/config.json", Read(output + "/extras/bin/data/config.json"));
            Assert.Empty(Files(output + "/other"));
            Assert.False(File.Exists(PathOf(output + "/extras/bin/App.dll")));
        }
    }

    [Fact]
    public void RuntimeCopyIndexRequiresMatchingBytesAndModes()
    {
        string[] candidates = OperatingSystem.IsWindows() ? ["Shared.dll", "Changed.dll", "Missing.pdb"] : ["Shared.dll", "Changed.dll", "Missing.pdb", "Mode.dll"];
        var copies = candidates.ToDictionary(n => "app/" + n, n => "lib/" + n);
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app", "lib" }, DependencyCopies = copies });
        string[] files = [.. copies.Values, "lib/Undeclared.dll"];
        foreach (bool stale in new[] { true, false })
        {
            string staging = stale ? "stale" : "valid", output = staging + "/published";
            foreach (string path in files.Concat(copies.Keys).Where(p => p != "app/Missing.pdb"))
            {
                Write(staging + "/workspace/" + path, path == "app/Changed.dll" ? "edit" : "orig");
                if (!OperatingSystem.IsWindows() && path == "app/Mode.dll") File.SetUnixFileMode(PathOf(staging + "/workspace/" + path), (UnixFileMode)493);
            }
            Json(staging + "/report.json", new { });
            Json(staging + "/plan.json", new { Files = files, Directories = new[] { "app", "lib" }, Copies = new Dictionary<string, string[]> { ["app"] = stale ? files : copies.Values.ToArray() } });
            string result = Publish(staging, output, plan: staging + "/plan.json", success: !stale);
            if (stale) Assert.Contains("Undeclared runtime copy", result);
        }
        const string published = "valid/published", index = published + "/copies/app.json";
        Assert.Equal(new[] { "Shared.dll" }, JsonNode.Parse(Read(index))!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(File.Exists(PathOf(published + "/extras/app/Shared.dll")));
        var entries = copies.Select(p => JsonSerializer.Serialize(new { source = PathOf(published + "/files/" + p.Value), path = p.Key, copies = PathOf(index) })).ToList();
        entries.AddRange(Directory.EnumerateFileSystemEntries(PathOf(published + "/extras/app")).Select(p => JsonSerializer.Serialize(new { source = p, path = "app/" + Path.GetFileName(p) })));
        Write("params", string.Join('\n', entries) + "\n");
        Json("request.json", new { output = PathOf("layout") });
        Invoke(ArtifactRunner, true, "layout", PathOf("request.json"), "@" + PathOf("params"));
        Assert.Equal("orig", Read("layout/app/Shared.dll")); Assert.Equal("edit", Read("layout/app/Changed.dll"));
        Assert.False(File.Exists(PathOf("layout/app/Missing.pdb")));
        if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)493, File.GetUnixFileMode(PathOf("layout/app/Mode.dll")) & (UnixFileMode)511);
    }

    [Fact]
    public void ExternalReferenceAssembliesNeverBecomeRuntimeProducts()
    {
        const string producer = "lib/Library.dll", symbols = "lib/Library.pdb";
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app" }, DependencyCopies = new Dictionary<string, string> { ["app/Library.dll"] = producer, ["app/Library.pdb"] = symbols } },
            2, new Dictionary<string, object> { ["Library.csproj"] = new { Framework = "net11.0", Implementation = producer, Symbols = symbols, Reference = "obj/ref/Library.dll" } },
            new { Inputs = new[] { "Library.csproj" }, OutputDirectories = new[] { "lib" } });
        foreach (string name in new[] { "missing-index", "changed", "valid" })
        {
            foreach (string path in new[] { "app/Library.dll", producer, ".graph-refs/" + producer })
                Write(name + "/workspace/" + path, name == "changed" && path.StartsWith("app/", StringComparison.Ordinal) ? "altered" : "ref");
            Json(name + "/report.json", new { });
            var copies = new Dictionary<string, string[]>();
            if (name != "missing-index") copies["app"] = [symbols, producer];
            Json(name + "/plan.json", new { Files = Array.Empty<string>(), Directories = new[] { "app" }, Copies = copies });
            string result = Publish(name, name + "/output", plan: name + "/plan.json", success: name == "valid");
            if (name != "valid") Assert.Contains("external runtime copy", result);
            else
            {
                Assert.Equal(new[] { "Library.dll", "Library.pdb" }, JsonNode.Parse(Read(name + "/output/copies/app.json"))!.AsArray().Select(n => n!.GetValue<string>()));
                Assert.DoesNotContain(Files(name + "/output"), p => p.EndsWith(".dll", StringComparison.Ordinal));
            }
        }
    }

    [Theory]
    [InlineData("references/app/Main.dll.json")]
    [InlineData("unused.txt")]
    public void SplitMetadataIsIndependentOfProjectAndInputOrder(string file)
    {
        const string implementation = "app/Main.dll";
        string[] children = ["a.csproj", "Z.csproj"];
        var external = children.ToDictionary(child => child, child => new RulesMSBuild.ExternalProject(
            "net11.0", "lib/" + Path.ChangeExtension(child, "dll"), "", "", ReferenceOnly: true));
        Json("contract.json", new RulesMSBuild.GraphContract(RulesMSBuild.GraphContract.MaxVersion, "App.csproj", SdkVersion, new(), [], new()
        {
            ["App.csproj"] = new([], ["app"], Configurations: [new(new(), [], [], CompilerReferencesComplete: true)]),
        }, ExternalProjects: external, PartitionReferences: new() { ["App.csproj"] = [] }));
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(GraphRunner);
        var identity = $"{System.Reflection.AssemblyName.GetAssemblyName(GraphRunner).FullName}|{version.FileMajorPart}.{version.FileMinorPart}.{version.FileBuildPart}.{version.FilePrivatePart}";
        foreach (string run in new[] { "forward", "reverse" })
        {
            var staging = run + "/staging";
            Json(staging + "/report.json", new { });
            Directory.CreateDirectory(PathOf(staging, "workspace/app"));
            Directory.CreateDirectory(PathOf(staging, "workspace/.graph-refs/lib"));
            File.Copy(GraphRunner, PathOf(staging, "workspace", implementation));
            foreach (var binding in external.Values)
            {
                File.Copy(GraphRunner, PathOf(staging, "workspace", binding.InputPath));
                Json(staging + "/workspace/" + binding.DependenciesPath, new { Names = Array.Empty<string>(), Versions = children.ToDictionary(child => child, _ => identity) });
            }
            var versions = children.ToDictionary(child => child, child => external[child].Implementation);
            var indirect = children.ToDictionary(child => child, child => child == "a.csproj" ? "Z.dll" : "a.dll");
            Json("plan.json", new { Files = new[] { implementation }, Directories = new[] { "app" }, References = new[] { implementation },
                Versions = new Dictionary<string, Dictionary<string, string>> { [implementation] = versions }, Indirect = indirect });
            Publish(staging, run, plan: "plan.json");
            Array.Reverse(children);
        }
        Assert.Equal(File.ReadAllBytes(PathOf("forward", file)), File.ReadAllBytes(PathOf("reverse", file)));
        if (file == "unused.txt")
            Assert.Equal(new[] { "Z.dll", "a.dll" }, File.ReadAllLines(PathOf("forward", file)));
        else
            Assert.Equal(new[] { "Z.csproj", "a.csproj" }, JsonNode.Parse(Read("forward/" + file))!["Versions"]!.AsObject().Select(pair => pair.Key));
    }

    [Fact]
    public void OmittedLayoutsPreserveFilesAndEvaluatedReferenceMetadata()
    {
        const string implementation = "app/Main.dll", active = "lib/Microsoft.Build.dll", inactive = "lib/Microsoft.Build.Framework.dll";
        string[] files = [implementation, active, inactive];
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app", "lib" }, OutputFiles = new[] { "app/explicit.txt" },
            DependencyCopies = new Dictionary<string, string> { ["app/Microsoft.Build.dll"] = active } });
        string? reference = null;
        foreach (string name in new[] { "all", "omitted", "none" })
        {
            string staging = name + "/staging", output = name + "/output";
            Populate(staging, ["app/Main.deps.json", "app/explicit.txt", "app/data/config.json", "lib/state.txt"]);
            foreach (var (path, source) in new[] { (implementation, GraphRunner), (active, Path.Combine(SelectedSdk, "Microsoft.Build.dll")),
                (inactive, Path.Combine(SelectedSdk, "Microsoft.Build.Framework.dll")) })
            {
                string destination = PathOf(staging + "/workspace/" + path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination);
            }
            // The evaluated dependency exists in metadata even when its copy is
            // missing or transformed. The inactive candidate must never enter it.
            if (name != "none") Write(staging + "/workspace/app/Microsoft.Build.dll", "transformed");
            Json(staging + "/report.json", new { });
            Json(name + "/plan.json", new { Files = files, Directories = name == "all" ? new[] { "app", "lib" } : name == "omitted" ? ["lib"] : Array.Empty<string>(),
                OmittedDirectories = name == "all" ? Array.Empty<string>() : name == "omitted" ? ["app"] : new[] { "app", "lib" },
                Copies = new Dictionary<string, string[]> { ["app"] = [active, inactive] }, References = new[] { implementation }, Grouped = true,
                Versions = new Dictionary<string, Dictionary<string, string>> { [implementation] = new() { ["Library.csproj"] = active } } });
            Publish(staging, output, plan: name + "/plan.json");
            string metadata = Read(output + "/references/" + implementation + ".json");
            reference ??= metadata;
            Assert.Equal(reference, metadata);
            Assert.Equal(new[] { "Microsoft.Build" }, JsonNode.Parse(metadata)!["Names"]!.Deserialize<string[]>());
            Assert.Single(JsonNode.Parse(metadata)!["Versions"]!.AsObject());
            foreach (string file in files) Assert.True(File.Exists(PathOf(output + "/files/" + file)));
            Assert.Equal("app/explicit.txt", Read(output + (name == "all" ? "/extras" : "/other") + "/app/explicit.txt"));
            if (name == "all")
            {
                Assert.Equal("transformed", Read(output + "/extras/app/Microsoft.Build.dll"));
                Assert.Empty(JsonNode.Parse(Read(output + "/copies/app.json"))!.AsArray());
            }
            else
            {
                Assert.False(Directory.Exists(PathOf(output + "/extras/app")));
                Assert.False(File.Exists(PathOf(output + "/copies/app.json")));
                Assert.Equal("app/Main.deps.json", Read(staging + "/workspace/app/Main.deps.json"));
                Assert.Equal(new[] { "app/explicit.txt" }, Files(output + "/other"));
            }
            if (name == "none") Assert.False(Directory.Exists(PathOf(output + "/extras")));
        }
    }

    [Theory]
    [InlineData("all")]
    [InlineData("mixed")]
    [InlineData("none")]
    public void GroupedOutputTablesMatchLegacyCandidates(string selection)
    {
        const string implementation = "app/Main.dll", active = "lib/Microsoft.Build.dll", symbols = "lib/Microsoft.Build.pdb",
            inactive = "inactive/Microsoft.Build.Framework.dll";
        string[] files = [implementation, "app/Main.pdb", active, symbols, inactive, "inactive/Microsoft.Build.Framework.pdb"];
        var outputs = new Dictionary<string, string[]> { ["app"] = [implementation, "app/Main.pdb"], ["lib"] = [active, symbols],
            ["inactive"] = [inactive, "inactive/Microsoft.Build.Framework.pdb"] };
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = outputs.Keys.ToArray(),
            DependencyCopies = new Dictionary<string, string> { ["app/Microsoft.Build.dll"] = active, ["app/Microsoft.Build.pdb"] = symbols } });
        string[] selected = selection == "all" ? outputs.Keys.ToArray() : selection == "mixed" ? ["app"] : [];
        var omitted = outputs.Keys.Except(selected).ToArray();
        foreach (bool table in new[] { false, true })
        {
            string name = table ? "table" : "legacy", staging = name + "/staging", output = name + "/output";
            foreach (var (path, source) in new[] { (implementation, GraphRunner), (active, Path.Combine(SelectedSdk, "Microsoft.Build.dll")),
                (inactive, Path.Combine(SelectedSdk, "Microsoft.Build.Framework.dll")), ("app/Microsoft.Build.dll", Path.Combine(SelectedSdk, "Microsoft.Build.dll")) })
            {
                string destination = PathOf(staging + "/workspace/" + path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination);
            }
            Populate(staging, ["app/Main.pdb", symbols, "inactive/Microsoft.Build.Framework.pdb", "app/Main.deps.json", "app/data/config.json", "lib/state.txt"]);
            // Inactive and transformed copies remain SDK-authored layout files.
            Write(staging + "/workspace/app/Microsoft.Build.Framework.dll", "conditional");
            Write(staging + "/workspace/lib/Main.dll", "transformed");
            Json(staging + "/report.json", new { });
            var plan = JsonSerializer.SerializeToNode(new { Files = files, Directories = selected, OmittedDirectories = omitted, Grouped = true,
                References = new[] { implementation }, Versions = new Dictionary<string, Dictionary<string, string>> { [implementation] = new() { ["Library.csproj"] = active } } })!.AsObject();
            if (table) plan["GroupedOutputs"] = JsonSerializer.SerializeToNode(outputs);
            else plan["Copies"] = JsonSerializer.SerializeToNode(outputs.ToDictionary(pair => pair.Key,
                pair => files.Where(file => !pair.Value.Contains(file)).Order(StringComparer.Ordinal).ToArray()));
            Json(name + "/plan.json", plan);
            Publish(staging, output, plan: name + "/plan.json");
            var metadata = JsonNode.Parse(Read(output + "/references/" + implementation + ".json"))!;
            Assert.Equal(new[] { "Microsoft.Build" }, metadata["Names"]!.Deserialize<string[]>());
            foreach (string directory in outputs.Keys)
            {
                Assert.Equal(selected.Contains(directory), File.Exists(PathOf(output + "/copies/" + directory + ".json")));
            }
            if (selected.Contains("app"))
            {
                Assert.Equal(new[] { "Microsoft.Build.dll" }, JsonNode.Parse(Read(output + "/copies/app.json"))!.Deserialize<string[]>());
                Assert.Equal("conditional", Read(output + "/extras/app/Microsoft.Build.Framework.dll"));
                Assert.False(File.Exists(PathOf(output + "/extras/app/Microsoft.Build.dll")));
                Assert.False(File.Exists(PathOf(output + "/extras/app/Microsoft.Build.pdb")));
            }
            if (table)
            {
                Assert.Equal(Files("legacy/output"), Files(output));
                foreach (string file in Files(output))
                    Assert.Equal(File.ReadAllBytes(PathOf("legacy/output/" + file)), File.ReadAllBytes(PathOf(output + "/" + file)));
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void GroupedSingleOwnedOutputKeepsPlannedIndex(bool omitted, bool table)
    {
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app" } });
        Populate("staging", ["app/App.dll", "app/App.pdb", "app/App.deps.json"]);
        Json("staging/report.json", new { });
        var plan = JsonSerializer.SerializeToNode(new { Files = new[] { "app/App.dll", "app/App.pdb" }, Directories = omitted ? Array.Empty<string>() : new[] { "app" },
            OmittedDirectories = omitted ? new[] { "app" } : Array.Empty<string>(), Grouped = true })!.AsObject();
        // A true singleton has no index. An external edge may have been pruned
        // from the evaluated contract, but its grouped plan still declares one.
        if (table) plan["GroupedOutputs"] = new JsonObject { ["app"] = new JsonArray("app/App.dll", "app/App.pdb") };
        else plan["Copies"] = new JsonObject();
        Json("plan.json", plan);
        Publish("staging", "output", plan: "plan.json");
        Assert.Equal("app/App.dll", Read("output/files/app/App.dll"));
        Assert.Equal(table && !omitted, File.Exists(PathOf("output/copies/app.json")));
        if (table && !omitted) Assert.Empty(JsonNode.Parse(Read("output/copies/app.json"))!.AsArray());
        Assert.Equal(omitted, File.Exists(PathOf("staging/workspace/app/App.deps.json")));
    }

    [Theory]
    [InlineData("missing-directory")]
    [InlineData("extra-directory")]
    [InlineData("unknown-directory")]
    [InlineData("duplicate-directory")]
    [InlineData("overlap")]
    [InlineData("missing-product")]
    [InlineData("wrong-directory")]
    [InlineData("unsafe-product")]
    [InlineData("duplicate-product")]
    [InlineData("conflicting-producer")]
    [InlineData("external-producer")]
    [InlineData("external-symbols")]
    [InlineData("exact-product")]
    [InlineData("bad-pair")]
    [InlineData("null-pair")]
    [InlineData("null-product")]
    [InlineData("empty-implementation")]
    [InlineData("empty-symbols")]
    [InlineData("swapped-products")]
    [InlineData("wrong-symbols")]
    [InlineData("ungrouped")]
    [InlineData("legacy-copies")]
    public void GroupedOutputTablesRejectStaleOrAmbiguousDeclarations(string invalid)
    {
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app", "lib" } });
        Populate("staging", ["app/App.dll", "app/App.pdb", "lib/Library.dll", "lib/Library.pdb"]);
        Json("staging/report.json", new { });
        var outputs = new JsonObject { ["app"] = new JsonArray("app/App.dll", "app/App.pdb"), ["lib"] = new JsonArray("lib/Library.dll", "lib/Library.pdb") };
        var plan = new JsonObject { ["Files"] = new JsonArray("app/App.dll", "app/App.pdb", "lib/Library.dll", "lib/Library.pdb"), ["Directories"] = new JsonArray("app"),
            ["OmittedDirectories"] = new JsonArray("lib"), ["Grouped"] = true, ["GroupedOutputs"] = outputs };
        switch (invalid)
        {
            case "missing-directory": outputs.Remove("lib"); break;
            case "extra-directory": outputs["extra"] = new JsonArray("extra/Extra.dll", "extra/Extra.pdb"); break;
            case "unknown-directory": outputs.Remove("app"); outputs["other"] = new JsonArray("other/App.dll", "other/App.pdb"); plan["Directories"] = new JsonArray("other"); break;
            case "duplicate-directory": plan["Directories"] = new JsonArray("app", "app"); break;
            case "overlap": plan["Directories"] = new JsonArray("app", "lib"); break;
            case "missing-product": outputs["app"] = new JsonArray("app/Missing.dll", "app/Missing.pdb"); break;
            case "wrong-directory": outputs["app"] = new JsonArray("lib/Library.dll", "lib/Library.pdb"); break;
            case "unsafe-product": outputs["app"]![0] = "app/../App.dll"; plan["Files"]!.AsArray().Add("app/../App.dll"); break;
            case "duplicate-product": outputs["app"]![1] = "app/App.dll"; break;
            case "conflicting-producer": outputs["lib"] = new JsonArray("lib/App.dll", "lib/App.pdb"); plan["Files"]!.AsArray().Add("lib/App.dll"); plan["Files"]!.AsArray().Add("lib/App.pdb"); break;
            case "external-producer":
            case "external-symbols":
                var external = new Dictionary<string, object> { ["External.csproj"] = new { Framework = "net11.0",
                    Implementation = invalid == "external-producer" ? "outside/App.dll" : "outside/First.dll", Reference = "", Symbols = "outside/Shared.pdb" } };
                if (invalid == "external-symbols") external["Second.csproj"] = new { Framework = "net11.0", Implementation = "outside/Second.dll", Reference = "", Symbols = "outside/Shared.pdb" };
                Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app", "lib" } }, 2, external);
                break;
            case "exact-product": plan["Files"]!.AsArray().Add("app/Library.dll"); break;
            case "bad-pair": outputs["app"] = new JsonArray("app/App.dll"); break;
            case "null-pair": outputs["app"] = null; break;
            case "null-product": outputs["app"]![1] = null; break;
            case "empty-implementation": outputs["app"]![0] = ""; break;
            case "empty-symbols": outputs["app"]![1] = ""; break;
            case "swapped-products": outputs["app"] = new JsonArray("app/App.pdb", "app/App.dll"); break;
            case "wrong-symbols": outputs["app"]![1] = "app/Library.pdb"; break;
            case "ungrouped": plan["Grouped"] = false; break;
            case "legacy-copies": plan["Copies"] = new JsonObject(); break;
        }
        Json("plan.json", plan);
        string result = Publish("staging", "output", plan: "plan.json", success: false);
        Assert.Contains(invalid == "overlap" ? "Invalid omitted runtime directory" : "grouped", result, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Files("output"));
        Assert.Equal("app/App.dll", Read("staging/workspace/app/App.dll"));
        Assert.Equal("lib/Library.dll", Read("staging/workspace/lib/Library.dll"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectedLayoutsKeepExactProductsOutOfOtherTree(bool omitted)
    {
        const string app = "src/app/bin/net11", lib = "src/lib/bin/net11", obj = "src/lib/obj/net11";
        string[] files = [app + "/App.dll", lib + "/Library.dll", lib + "/Library.pdb", obj + "/ref/Library.dll", "src/lib/archive/result.txt"];
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { app, lib, obj, "src/retained" }, OutputFiles = new[] { files[^1] } });
        Populate("staging", [.. files, app + "/data/config.json", lib + "/private.json", "src/retained/state.txt"]);
        foreach (string directory in new[] { app + "/empty", lib + "/empty", "src/retained/empty" })
            Directory.CreateDirectory(PathOf("staging/workspace/" + directory));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(PathOf("staging/workspace/" + files[1]), (UnixFileMode)493);
        Json("staging/report.json", new { intermediates = new[] { new { Directory = obj, Reference = files[3] } } });
        Json("plan.json", new { Files = files, Directories = omitted ? new[] { app } : new[] { app, lib }, OmittedDirectories = omitted ? new[] { lib } : Array.Empty<string>() });
        Publish("staging", "output", plan: "plan.json");
        Assert.Equal(files.Order(StringComparer.Ordinal), Files("output/files"));
        foreach (string file in files) Assert.Equal(file, Read("output/files/" + file));
        if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)493, File.GetUnixFileMode(PathOf("output/files/" + files[1])));
        Assert.Equal(app + "/data/config.json", Read("output/extras/" + app + "/data/config.json"));
        Assert.True(Directory.Exists(PathOf("output/extras/" + app + "/empty")));
        Assert.True(Directory.Exists(PathOf("output/other/src/retained/empty")));
        Assert.Equal(new[] { "src/retained/state.txt" }, Files("output/other"));
        Assert.Equal(!omitted, Directory.Exists(PathOf("output/other/src/lib")));
        Assert.Equal(!omitted, Directory.Exists(PathOf("output/extras/" + lib + "/empty")));
        Assert.Equal(omitted, Directory.Exists(PathOf("staging/workspace/" + lib + "/empty")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectSelectedProductsRejectMissingFilesAndSymlinks(bool link)
    {
        const string file = "src/lib/bin/Library.dll";
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "src/lib/bin" } });
        Json("staging/report.json", new { });
        Json("plan.json", new { Files = new[] { file }, Directories = Array.Empty<string>(), OmittedDirectories = new[] { "src/lib/bin" } });
        if (link)
        {
            Write("input.dll", "private");
            Directory.CreateDirectory(PathOf("staging/workspace/src/lib/bin"));
            File.CreateSymbolicLink(PathOf("staging/workspace/" + file), PathOf("input.dll"));
        }
        string result = Publish("staging", "output", plan: "plan.json", success: false);
        Assert.Contains(link ? "Symlinks are not supported" : "Missing declared assembly product", result);
        Assert.Empty(Files("output/files"));
    }

    [Theory]
    [InlineData("unknown", "lib")]
    [InlineData("../app", "lib")]
    [InlineData("obj", "lib")]
    [InlineData("obj/product", "lib")]
    [InlineData("external", "lib")]
    [InlineData("app", "app")]
    [InlineData("app", "app/data")]
    [InlineData("app", "app/data/nested")]
    [InlineData("app/data", "app")]
    public void OmittedLayoutsRejectUnownedIntermediateAndOverlappingRoots(string omitted, string selected)
    {
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app", "app/data", "lib", "obj", "obj/product" } },
            2, new Dictionary<string, object> { ["Library.csproj"] = new { Implementation = "external/Library.dll", Symbols = "", Reference = "" } },
            new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "external" } });
        Populate("staging", ["app/private.txt", "obj/private.txt", "external/Library.dll"]);
        Json("staging/report.json", new { intermediates = new[] { new { Directory = "obj" } } });
        Json("plan.json", new { Files = Array.Empty<string>(), Directories = new[] { selected }, OmittedDirectories = new[] { omitted } });
        Assert.Contains("Invalid omitted runtime directory", Publish("staging", "output", plan: "plan.json", success: false));
        Assert.Empty(Files("output"));
        Assert.Equal("app/private.txt", Read("staging/workspace/app/private.txt"));
    }

    [Fact]
    public void OmittedLayoutsRejectDuplicateRootsAndStaleCopyCandidates()
    {
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app", "lib" },
            DependencyCopies = new Dictionary<string, string> { ["app/Missing.dll"] = "lib/Missing.dll" } });
        foreach (string name in new[] { "duplicate", "source", "copy", "directory", "input" })
        {
            Populate(name + "/staging", ["app/private.txt", "lib/declared.dll", "Code.cs"]);
            Json(name + "/staging/report.json", new { });
            Json(name + "/plan.json", new { Files = name == "input" ? new[] { "Code.cs" } : new[] { "lib/declared.dll" }, Directories = new[] { "lib" },
                OmittedDirectories = name == "duplicate" ? new[] { "app", "app" } : new[] { "app" },
                Copies = new Dictionary<string, string[]> { [name == "directory" ? "unknown" : "app"] = [name == "copy" ? "lib/Unknown.dll" : "lib/Missing.dll"] } });
            string result = Publish(name + "/staging", name + "/output", plan: name + "/plan.json", success: false);
            Assert.Contains(name == "duplicate" ? "Invalid omitted runtime directory" : name == "input" ? "Missing declared assembly product" : "Undeclared runtime copy", result);
            Assert.False(File.Exists(PathOf(name + "/output/files/Code.cs")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OmittedExternalCopiesRemainPrivate(bool grouped)
    {
        const string producer = "lib/Library.dll", symbols = "lib/Library.pdb";
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app" },
            DependencyCopies = new Dictionary<string, string> { ["app/Library.dll"] = producer, ["app/Library.pdb"] = symbols } },
            2, new Dictionary<string, object> { ["Library.csproj"] = new { Framework = "net11.0", Implementation = producer, Symbols = symbols, Reference = "obj/ref/Library.dll" } },
            new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "lib" } });
        foreach (string name in new[] { "missing-index", "missing-candidate", "valid" })
        {
            Populate(name + "/staging", ["app/Library.dll", "app/Library.pdb", "app/App.deps.json", ".graph-refs/" + producer]);
            Json(name + "/staging/report.json", new { });
            var copies = new Dictionary<string, string[]>();
            if (name != "missing-index") copies["app"] = name == "missing-candidate" ? [symbols] : [symbols, producer];
            Json(name + "/plan.json", new { Files = Array.Empty<string>(), Directories = Array.Empty<string>(), OmittedDirectories = new[] { "app" },
                Copies = copies, Grouped = grouped });
            string result = Publish(name + "/staging", name + "/output", plan: name + "/plan.json", success: name == "valid");
            if (name != "valid") Assert.Contains("Missing external runtime copy", result);
            Assert.Empty(Files(name + "/output/other"));
            Assert.Empty(Files(name + "/output/extras"));
            Assert.Empty(Files(name + "/output/copies"));
            foreach (string file in new[] { "app/Library.dll", "app/Library.pdb", "app/App.deps.json" })
                Assert.Equal(file, Read(name + "/staging/workspace/" + file));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OmittedLayoutsPreserveExternalReferenceVersions(bool grouped)
    {
        const string implementation = "app/Main.dll", symbols = "app/Main.pdb", producer = "lib/Microsoft.Build.dll";
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app" },
            DependencyCopies = new Dictionary<string, string> { ["app/Microsoft.Build.dll"] = producer } },
            2, new Dictionary<string, object> { ["Library.csproj"] = new { Framework = "net11.0", Implementation = producer, Symbols = "", Reference = "" } },
            new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "lib" } });
        string? metadata = null;
        foreach (bool omitted in new[] { false, true })
        {
            string name = omitted ? "omitted" : "selected", staging = name + "/staging", output = name + "/output";
            foreach (var (path, source) in new[] { (implementation, GraphRunner), (".graph-refs/" + producer, Path.Combine(SelectedSdk, "Microsoft.Build.dll")),
                ("app/Microsoft.Build.dll", Path.Combine(SelectedSdk, "Microsoft.Build.dll")) })
            {
                string destination = PathOf(staging + "/workspace/" + path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination);
            }
            Json(staging + "/report.json", new { });
            Write(staging + "/workspace/" + symbols, "symbols");
            var plan = JsonSerializer.SerializeToNode(new { Files = new[] { implementation, symbols }, Directories = omitted ? Array.Empty<string>() : new[] { "app" },
                OmittedDirectories = omitted ? new[] { "app" } : Array.Empty<string>(), Copies = new Dictionary<string, string[]> { ["app"] = [producer] },
                References = new[] { implementation }, Versions = new Dictionary<string, Dictionary<string, string>> { [implementation] = new() { ["Library.csproj"] = producer } } })!.AsObject();
            if (grouped)
            {
                plan.Remove("Copies");
                plan["Grouped"] = true;
                plan["GroupedOutputs"] = new JsonObject { ["app"] = new JsonArray(implementation, symbols) };
            }
            Json(name + "/plan.json", plan);
            Publish(staging, output, plan: name + "/plan.json");
            string actual = Read(output + "/references/" + implementation + ".json");
            metadata ??= actual;
            Assert.Equal(metadata, actual);
            Assert.Equal(new[] { "Microsoft.Build" }, JsonNode.Parse(actual)!["Names"]!.Deserialize<string[]>());
            Assert.Contains("Microsoft.Build, Version=", JsonNode.Parse(actual)!["Versions"]!["Library.csproj"]!.GetValue<string>());
            Assert.Empty(Files(output + "/other"));
            Assert.Empty(Files(output + "/extras"));
            Assert.Equal(omitted, File.Exists(PathOf(staging + "/workspace/app/Microsoft.Build.dll")));
            Assert.Equal(!omitted, File.Exists(PathOf(output + "/copies/app.json")));
        }
    }

    [Theory]
    [InlineData("", "Pack", "Library/bin/Release/Library.1.0.0.nupkg")]
    [InlineData("<PackageOutputPath>../packages/</PackageOutputPath><PackageId>Demo</PackageId><PackageVersion>1.2.3.0+build</PackageVersion><IncludeSymbols>true</IncludeSymbols><SymbolPackageFormat>snupkg</SymbolPackageFormat>", "Pack", "packages/Demo.1.2.3.nupkg|packages/Demo.1.2.3.snupkg")]
    [InlineData("<OutputFileNamesWithoutVersion>true</OutputFileNamesWithoutVersion><IncludeSymbols>true</IncludeSymbols>", "Pack", "Library/bin/Release/Library.nupkg|Library/bin/Release/Library.symbols.nupkg")]
    [InlineData("<PublishDir>../dist/</PublishDir>", "Publish", "dist/Library.dll|dist/Library.deps.json")]
    public void FreshPackagingOwnsOnlyItsSelectedProducts(string properties, string target, string productList)
    {
        string[] products = productList.Split('|');
        Write("workspace/Library/Library.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework>" + properties + "</PropertyGroup></Project>");
        Write("workspace/Library/Code.cs", "public class Library {}");
        Invoke(Runner, true, PathOf("workspace"), SelectedSdk, "Library/Library.csproj");
        const string contract = "workspace/graph.generated.json", published = "published";
        var configuration = JsonNode.Parse(Read(contract))!["Projects"]!["Library/Library.csproj"]!["Configurations"]![0]!;
        if (target == "Pack")
        {
            Assert.Equal(products.Order(StringComparer.Ordinal), configuration["PackOutputFiles"]!.AsArray().Select(n => n!.GetValue<string>()).Order(StringComparer.Ordinal));
            Assert.DoesNotContain("Library/bin/Release", configuration["OutputDirectories"]!.AsArray().Select(n => n!.GetValue<string>()));
        }
        else Assert.Equal("dist", configuration["PublishDirectory"]!.GetValue<string>());
        JsonNode? Build(string name, bool success = true)
        {
            foreach (string directory in new[] { "workspace/Library/bin", "workspace/Library/obj", "workspace/dist", "workspace/packages", published })
                if (Directory.Exists(PathOf(directory))) Directory.Delete(PathOf(directory), true);
            string result = Invoke(GraphRunner, success, "action", PathOf("workspace"), PathOf(contract), PathOf("report.json"), name, "--publish", PathOf(published), "0");
            return success ? JsonNode.Parse(Read(published + "/report.json")) : JsonValue.Create(result);
        }
        byte[] Export(string product, string name, bool success = true)
        {
            string output = "exports/" + Path.GetFileName(product);
            if (File.Exists(PathOf(output))) File.Delete(PathOf(output));
            Json("export.json", new { contract = PathOf(contract), workspace = PathOf(published + "/workspace"), path = product, target = name, output = PathOf(output) });
            string result = Invoke(ArtifactRunner, success, "graph-output", PathOf("export.json"));
            if (!success) { Assert.Contains("Graph output is not declared", result); return []; }
            byte[] bytes = File.ReadAllBytes(PathOf(output));
            Assert.Equal(File.ReadAllBytes(PathOf(published + "/workspace/" + product)), bytes);
            return bytes;
        }
        Assert.Equal(1, Build("Build")!["evaluatedProjects"]!.GetValue<int>());
        Assert.True(File.Exists(PathOf(published + "/workspace/Library/obj/Release/net11.0/ref/Library.dll")));
        foreach (string path in new[] { "workspace/Library/Library.csproj", "workspace/Library/obj/project.assets.json", "intermediates" }) Assert.False(Path.Exists(PathOf(published + "/" + path)));
        foreach (string product in products) Assert.False(File.Exists(PathOf(published + "/workspace/" + product)));
        Assert.Equal(1, Build(target)!["evaluatedProjects"]!.GetValue<int>());
        var cold = products.ToDictionary(p => p, p => Export(p, target));
        Export(products[0], "Build", false);
        if (target == "Pack")
        {
            string sibling = Path.GetDirectoryName(products[0])!.Replace('\\', '/') + "/Unrelated.nupkg";
            Write(published + "/workspace/" + sibling, "unrelated"); Export(sibling, target, false);
        }
        Build(target);
        foreach (string product in products)
        {
            byte[] actual = Export(product, target);
            Assert.Equal(cold[product], actual);
            if (target == "Pack")
            {
                using var zip = new ZipArchive(new MemoryStream(actual));
                Assert.NotEmpty(zip.Entries);
                Assert.All(zip.Entries, entry => Assert.Equal(new DateTime(1980, 1, 1), entry.LastWriteTime.DateTime));
            }
        }
        if (properties.Length == 0 || target == "Publish")
        {
            string declared = target == "Pack" ? products[0] : "dist";
            Write(contract, Read(contract).Replace("\"" + declared + "\"", "\"missing-product\""));
            Assert.Contains("Missing SDK " + target + " output", Build(target, false)!.GetValue<string>());
        }
    }
}
