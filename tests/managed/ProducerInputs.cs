using System.Text.Json.Nodes;
using RulesMSBuild;

public sealed class ProducerInputs : InputFixture
{
    private static string Pipelines => Directory.EnumerateFiles(Path.Combine(SDK, "shared/Microsoft.NETCore.App"),
        "System.IO.Pipelines.dll", SearchOption.AllDirectories).First();

    [Fact]
    public void AssemblyReferencesRequireExplicitProducerLabels()
    {
        const string reference = """Include="System.IO.Pipelines" HintPath="inputs/Pipelines.dll" """;
        string project = Project.Replace("</Project>", $"<ItemGroup><Reference {reference}/></ItemGroup></Project>");
        Write(App, project);
        Assert.Contains("label-bound assembly references", Sync(success: false));
        using var producer = new TemporaryFolder();
        File.Copy(Pipelines, producer.At("Pipelines.dll"));
        const string json = """
            {"inputs":[{"path":"inputs/Pipelines.dll","label":"@producer//:assembly","runfile":"Pipelines.dll"}],"packages":[],"packageLock":null}
            """;
        var flags = Manifest(producer, json);
        Sync(flags: flags);
        Assert.Contains("inputs/Pipelines.dll", Strings(Configuration(Graph())["Inputs"]));
        Assert.Contains("\"@producer//:assembly\":\"inputs/Pipelines.dll\"", Read(Declaration));
        Sync(flags: [.. flags, "--check"]);
        Write(App, project.Replace(reference, "Include=\"inputs/Pipelines.dll\" "));
        Sync(flags: flags);
        Assert.Contains("inputs/Pipelines.dll", Strings(Configuration(Graph())["Inputs"]));
        Sync(flags: [.. flags, "--check"]);
        Sync(flags: [.. flags, .. Resolve]);
        Manifest(producer, json.Replace("inputs/Pipelines.dll", "inputs/Other.dll"));
        Assert.Contains("label-bound assembly references", Sync(flags: flags, success: false));
    }

    [Fact]
    public void SharedEvaluationProducersCannotSkipRestore()
    {
        using var producer = new TemporaryFolder();
        File.WriteAllText(producer.At("Mapped.cs"), "public class Generated {}");
        var flags = Manifest(producer, """
            {"inputs":[{"path":"App/Mapped.cs","label":":producer","runfile":"Mapped.cs"}],"packages":[]}
            """);
        const string app = "App/App.csproj";
        Write("Lib/Lib.csproj", Project.Replace("<OutputType>Exe</OutputType>", ""));
        string xml = Project.Replace("</Project>", """<ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup></Project>""");
        Write(app, xml);
        Sync(flags: flags, entry: app);
        Assert.Contains("restore_compile_inputs = [\"App/Mapped.cs\"]", Read(Declaration));
        Write(app, xml.Replace("</ItemGroup>", """<ProducerFiles Include="Mapped.cs" /></ItemGroup>"""));
        Sync(Mapping(app, new { evaluationItems = new[] { "ProducerFiles" } }), flags, entry: app);
        Assert.Contains("App/Mapped.cs", Strings(Graph()["SharedInputs"]));
        Assert.Contains("restore_compile_inputs = []", Read(Declaration));
    }

    [Fact]
    public void RemovedModeFlagIsRejected() => Assert.Contains("Unknown", Sync(flags: ["--graph"], success: false));

    [Fact]
    public void ConfigurationIsDirect()
    {
        Sync(flags: ["--configuration", "Debug"]);
        Assert.Equal("Debug", (string?)Graph()["Properties"]!["Configuration"]);
    }

    [Fact]
    public void ReferenceTreeRetainsOneProducerAndRejectsUnsafeMembers()
    {
        Write(App, Project.Replace("</Project>", """
            <ItemGroup><Reference Include="System.IO.Pipelines" HintPath="artifacts/bin/ref/Pipelines.dll" />
            <Reference Include="System.Text.Json" HintPath="artifacts/bin/ref/nested/Json.dll" /></ItemGroup></Project>
            """));
        using var producer = new TemporaryFolder();
        Directory.CreateDirectory(producer.At("tree/nested"));
        File.Copy(Pipelines, producer.At("tree/Pipelines.dll"));
        File.Copy(Path.Combine(Path.GetDirectoryName(Pipelines)!, "System.Text.Json.dll"), producer.At("tree/nested/Json.dll"));
        const string json = """
            {"inputs":[{"path":"artifacts/bin/ref","label":"@producer//:tree","runfile":"tree","directory":true}],"packages":[],"packageLock":null}
            """;
        var flags = Manifest(producer, json);
        Sync(flags: flags);
        string generated = Read(Declaration);
        Assert.Contains("\"@producer//:tree\":\"artifacts/bin/ref\"", generated);
        var graph = Graph();
        Assert.Equal(12, (int)graph["Version"]!);
        var trees = graph["InputTrees"]!;
        Assert.True(JsonNode.DeepEquals(trees, JsonNode.Parse("""
            {"artifacts/bin/ref":{"Files":["artifacts/bin/ref/Pipelines.dll","artifacts/bin/ref/nested/Json.dll"],"Directories":["artifacts/bin/ref/nested"]}}
            """)));
        Assert.All(Strings(trees["artifacts/bin/ref"]!["Files"]), file => Assert.Contains(file, Strings(graph["SharedInputs"])));
        Assert.DoesNotContain("\"artifacts/bin/ref/Pipelines.dll\"", generated);
        Sync(flags: [.. flags, "--check"]);
        Sync(flags: [.. flags, .. Resolve]);
        Directory.CreateSymbolicLink(producer.At("linked"), producer.At("tree"));
        Manifest(producer, json.Replace("\"tree\"", "\"linked\""));
        Sync(flags: [.. flags, .. Resolve]);
        Write("artifacts/bin/ref/authored.txt", "owned");
        Assert.Contains("colliding source input", Sync(flags: flags, success: false));
        Directory.Delete(PathOf("artifacts/bin/ref"), true);
        File.CreateSymbolicLink(producer.At("tree/nested/escape"), producer.At("inputs.json"));
        Assert.Contains("tree symlinks are unsupported", Sync(flags: flags, success: false));
        File.Delete(producer.At("tree/nested/escape"));
        Directory.CreateDirectory(producer.At("tree/.nuget"));
        File.WriteAllText(producer.At("tree/.nuget/injected"), "reserved");
        Assert.Contains("reserved sync input", Sync(flags: flags, success: false));
    }

    private void Clean(params string[] directories)
    {
        foreach (var directory in directories)
            if (Directory.Exists(PathOf(directory)))
                Directory.Delete(PathOf(directory), true);
    }

    [Fact]
    public void BuildOnlyProducersSeparateRestoreContentAndKeepLayout()
    {
        using var temp = new TemporaryFolder();
        Directory.CreateDirectory(temp.At("tree/empty"));
        File.WriteAllText(temp.At("tree/data.txt"), "first build content");
        File.WriteAllText(temp.At("single.txt"), "single build content");
        const string json = """
            {"inputs":[
              {"path":"producer","label":"@producer//:tree","runfile":"tree","directory":true,"buildOnly":true},
              {"path":"single.txt","label":"@producer//:file","runfile":"single.txt","buildOnly":true}
            ],"packages":[]}
            """;
        var flags = Manifest(temp, json);
        Assert.Contains("requires preparedRestore", Sync(flags: flags, success: false));
        string project = Project.Replace("</Project>", """<ItemGroup><ProducerFiles Include="producer/*.txt;single.txt" /></ItemGroup></Project>""");
        Write(App, project);
        var defaults = new { preparedRestore = true, evaluationItems = new[] { "ProducerFiles" } };
        var mapping = new { projectDefaults = defaults };
        Sync(mapping, flags);
        var graph = Graph();
        Assert.Equal(13, (int)graph["Version"]!);
        string[] buildInputs = Strings(graph["Restore"]!["BuildInputs"]);
        Assert.Equal(["producer/data.txt", "single.txt"], buildInputs);
        Assert.Empty(graph["DefinitionDigests"]!.AsObject().Select(pair => pair.Key).Intersect(buildInputs));
        Assert.Empty(Strings(graph["Restore"]!["Inputs"]).Intersect(buildInputs));
        Assert.Equal(["producer/empty"], Strings(graph["InputTrees"]!["producer"]!["Directories"]));
        Assert.Contains("producer", Strings(graph["InputDirectories"]));
        string[] declarations = Read(Declaration).Split("    msbuild_graph_restore(", 2)[1].Split("    msbuild_graph(", 2);
        Assert.DoesNotContain("@producer//", declarations[0]);
        Assert.Contains("@producer//:tree", declarations[1]);
        Assert.Contains("@producer//:file", declarations[1]);
        var generated = Snapshot(Outputs);
        foreach (var output in Outputs)
            File.Delete(PathOf(output));
        string payload = temp.At("contract.json");
        string prepared = temp.At("prepared");
        string report = temp.At("report.json");
        (int Code, string Stdout, string Stderr) PrepareGraph(JsonNode contract)
        {
            File.WriteAllText(payload, contract.ToJsonString());
            return Run(Dotnet, [GraphRunner, "prepare", Root, payload, report, prepared]);
        }

        foreach (string? invalid in new string?[] { null, "single.txt", App, "missing.txt" })
        {
            var modified = graph.DeepClone();
            if (invalid is null)
                modified["Version"] = 12;
            else
                modified["Restore"]!["BuildInputs"]!.AsArray().Add(invalid);
            var failed = PrepareGraph(modified);
            Assert.NotEqual(0, failed.Code);
            Assert.Contains("Build-only Restore inputs", failed.Stderr);
            Assert.False(Path.Exists(PathOf("producer/data.txt")));
            Assert.False(Path.Exists(prepared));
        }
        var result = PrepareGraph(graph);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        Assert.Empty(File.ReadAllBytes(PathOf("producer/data.txt")));
        Assert.Empty(File.ReadAllBytes(PathOf("single.txt")));
        File.Copy(temp.At("tree/data.txt"), PathOf("producer/data.txt"), true);
        File.Copy(temp.At("single.txt"), PathOf("single.txt"), true);
        var env = new Dictionary<string, string?> { ["RULES_MSBUILD_GRAPH_PREPARED_RESTORE"] = prepared };
        foreach (var content in new[] { "first content", "changed content" })
        {
            Write("producer/data.txt", content);
            Clean("bin", "obj/Release");
            var action = Run(Dotnet, [GraphRunner, "action", Root, payload, report], env: env);
            Assert.True(action.Code == 0, action.Stdout + action.Stderr);
            Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(report))!["evaluatedProjects"]!);
        }
        Clean("producer", "bin", "obj");
        File.Delete(PathOf("single.txt"));
        foreach (var (name, content) in generated)
            File.WriteAllBytes(PathOf(name), content);

        // Build-only bytes may change, but membership still determines Restore layout.
        File.WriteAllText(temp.At("tree/data.txt"), "second build content");
        File.WriteAllText(temp.At("single.txt"), "second single content");
        Sync(mapping, [.. flags, "--check"]);
        File.WriteAllText(temp.At("tree/added.txt"), "new member");
        Sync(mapping, [.. flags, "--check"], success: false);
        Sync(mapping, flags);
        var reviewed = new { projectDefaults = new { defaults.preparedRestore, defaults.evaluationItems, restoreInputs = new[] { "producer/data.txt" } } };
        Assert.Contains("explicit Restore input", Sync(reviewed, flags, success: false));
        Assert.Contains("package task input", Sync(mapping, [.. flags, "--package-input", "producer/data.txt"], success: false));

        Manifest(temp, json.Replace("\"buildOnly\":true", "\"buildOnly\":false"));
        Sync(mapping, flags);
        var conservative = Graph();
        foreach (var path in buildInputs)
        {
            Assert.Contains(path, Strings(conservative["Restore"]!["Inputs"]));
            Assert.False(conservative["DefinitionDigests"]!.AsObject().ContainsKey(path));
        }
        File.WriteAllText(temp.At("single.txt"), "third single content");
        Sync(mapping, [.. flags, "--check"]);
        Manifest(temp, json);
        File.WriteAllText(temp.At("single.txt"), "<Project><PropertyGroup><Extra>true</Extra></PropertyGroup></Project>");
        Write(App, project.Replace("</Project>", """<Import Project="single.txt" /></Project>"""));
        Assert.Contains("definition", Sync(mapping, flags, success: false));
    }

    [Fact]
    public void TreeContractGuardsMembershipAndHashesBytes()
    {
        using var temp = new TemporaryFolder();
        Directory.CreateDirectory(temp.At("producer/empty"));
        Directory.CreateDirectory(temp.At("empty"));
        string member = temp.At("producer/data.txt");
        File.WriteAllText(member, "one");
        var flags = Manifest(temp, """
            {"inputs":[{"path":"inputs","label":"@producer//:tree","runfile":"producer","directory":true},
                       {"path":"empty-tree","label":"@producer//:empty","runfile":"empty","directory":true}],"packages":[],"packageLock":null}
            """);
        var attributes = File.GetAttributes(member);
        File.SetAttributes(member, attributes | FileAttributes.ReadOnly);
        try
        {
            Sync(flags: flags);
            Assert.True(File.GetAttributes(member).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal("one", File.ReadAllText(member));
        }
        finally
        {
            File.SetAttributes(member, attributes);
        }

        var graph = Graph();
        string contract = temp.At("contract.json");
        File.Move(PathOf(Contract), contract);
        File.Delete(PathOf(Declaration));
        var trees = graph["InputTrees"]!;
        Assert.Equal(["inputs/empty"], Strings(trees["inputs"]!["Directories"]));
        Assert.False(Path.Exists(PathOf("NuGet.Config")));
        foreach (var project in graph["Projects"]!.AsObject())
            foreach (var node in project.Value!["Configurations"]!.AsArray())
                Assert.DoesNotContain("NuGet.Config", Strings(node!["Inputs"]));
        Assert.True(JsonNode.DeepEquals(trees["empty-tree"], JsonNode.Parse("""{"Files":[],"Directories":[]}""")));
        Assert.Contains("empty-tree", Strings(graph["InputDirectories"]));
        CopyTree(temp.At("producer"), PathOf("inputs"));
        Directory.CreateDirectory(PathOf("empty-tree"));

        void Build(bool membershipChanged = false)
        {
            Clean("bin", "obj");
            string report = temp.At("report.json");
            var result = Run(Dotnet, [GraphRunner, "action", Root, contract, report]);
            Assert.True((result.Code != 0) == membershipChanged, result.Stdout + result.Stderr);
            if (membershipChanged)
                Assert.Contains("membership changed; rerun sync", result.Stdout + result.Stderr);
            else
                Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(report))!["evaluatedProjects"]!);
        }
        Build();
        Build();
        Write("inputs/data.txt", "two");
        Build();
        Write("inputs/new.txt", "new");
        Build(membershipChanged: true);
        File.Delete(PathOf("inputs/new.txt"));
        Directory.CreateDirectory(PathOf("inputs/new-directory"));
        Build(membershipChanged: true);
        Directory.Delete(PathOf("inputs/new-directory"));
        Directory.Delete(PathOf("inputs/empty"));
        Build(membershipChanged: true);
    }

    [Fact]
    public void AnalyzerProjectReferenceUsesImplementation()
    {
        Write("Generator/Generator.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        Write("Generator/Code.cs", "public class Generator {}");
        Write(App, Project.Replace("</Project>",
            """<ItemGroup><ProjectReference Include="Generator/Generator.csproj" ReferenceOutputAssembly="false" OutputItemType="Analyzer" /></ItemGroup></Project>"""));
        Sync();
        var graph = Graph();
        Assert.True((int)graph["Version"]! >= 3);
        Assert.Equal(["Generator/Generator.csproj"], Strings(Configuration(graph)["ImplementationDependencies"]));
    }

    [Fact]
    public void SdkArtifactOnlyProjectRetainsReviewedOutputs()
    {
        string project = Project.Replace("""<Project Sdk="Microsoft.NET.Sdk">""", """<Project><Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />""")
            .Replace("</Project>", """<Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" /><Target Name="Build"><WriteLinesToFile File="artifact.txt" Lines="produced" Overwrite="true" /></Target></Project>""");
        Write(App, project);
        Sync(new
        {
            entryProperties = new Dictionary<string, object> { [App] = new { TargetPath = "" } },
            projects = new Dictionary<string, object>
            {
                [App] = new { outputFiles = new[] { "artifact.txt" }, documents = Documents(App, project, "Build") }
            }
        });
        var node = Configuration(Graph());
        Assert.Empty(Strings(node["OutputDirectories"]));
        Assert.Equal(["artifact.txt"], Strings(node["OutputFiles"]));
    }

    [Fact]
    public void StaleInputsRequireResync()
    {
        Sync();
        Write(App, Project.Replace("net11.0", "net9.0"));
        Assert.Contains("stale", Sync(flags: ["--check"], success: false), StringComparison.OrdinalIgnoreCase);
    }
}
