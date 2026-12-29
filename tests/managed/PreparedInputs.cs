using System.Text.Json;
using System.Text.Json.Nodes;
using RulesMSBuild;

public sealed class PreparedInputs : InputFixture
{
    [Fact]
    public void OptInProfilingPreservesDeclarations()
    {
        const string prefix = "PROJECT_SYNC_PROFILE ";
        const string evaluationPrefix = "PROJECT_SYNC_EVALUATION ";
        Dictionary<string, byte[]>? expected = null;
        foreach (string? enabled in new string?[] { null, "1" })
        {
            var result = Run(Dotnet, [Runner, Root, SelectedSdk, App, .. Resolve],
                env: new Dictionary<string, string?> { ["DOTNET_ROOT"] = SDK, ["RULES_MSBUILD_SYNC_PROFILE"] = enabled });
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            var lines = result.Stderr.Split('\n');
            var phases = lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
                .Select(line => JsonNode.Parse(line[prefix.Length..])!)
                .ToDictionary(phase => phase["phase"]!.GetValue<string>());
            var evaluations = lines.Where(line => line.StartsWith(evaluationPrefix, StringComparison.Ordinal))
                .Select(line => JsonNode.Parse(line[evaluationPrefix.Length..])!);
            if (enabled == "1")
            {
                foreach (var phase in new[] { "sync-total", "entry-discovery", "input-discovery", "graph-evaluation",
                    "producer-bindings", "offline-restore", "private-build", "contract-construction", "contract-serialization", "contract-publication" })
                {
                    Assert.True((double)phases[phase]["seconds"]! >= 0);
                }
                Assert.Equal("sum", (string?)phases["input-discovery"]["elapsedKind"]);
                Assert.Equal(1, (int)phases["input-discovery"]["calls"]!);
                if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
                {
                    Assert.True((long)phases["sync-total"]["processPeakRssBytes"]! > 0);
                }
                var evaluation = Assert.Single(evaluations);
                Assert.Equal(1, (long)evaluation["compilations"]!);
                Assert.True((double)evaluation["compilerSeconds"]! > 0);
            }
            else
            {
                Assert.Empty(phases);
                Assert.Empty(evaluations);
            }
            if (expected is not null)
                Assert.Equal(expected, Snapshot(Outputs));
            expected = Snapshot(Outputs);
        }
    }

    [Fact]
    public void PreparedPublicationChecksBothOutputsAndRejectsLinks()
    {
        Sync();
        using var prepared = new TemporaryFolder();
        var expected = Snapshot(Outputs);
        foreach (var (name, content) in expected)
            File.WriteAllBytes(prepared.At(name), content);

        (int Code, string Stdout, string Stderr) Publish(params string[] flags) =>
            Run(Dotnet, [Runner, "publish", prepared.Root, Root, .. flags]);

        Assert.Equal(0, Publish("--check").Code);
        foreach (string name in Outputs)
            Write(name, Read(name).Replace("\n", "\r\n"));
        Assert.NotEqual(0, Publish("--check").Code);
        Assert.Equal(0, Publish().Code);
        Assert.Equal(expected, Snapshot(Outputs));
        Write(Declaration, "# authored file\n");
        var result = Publish();
        Assert.NotEqual(0, result.Code);
        Assert.Contains("Refusing to overwrite", result.Stderr);
        Assert.Equal(expected[Contract], File.ReadAllBytes(PathOf(Contract)));
        File.Delete(PathOf(Declaration));
        File.CreateSymbolicLink(PathOf(Declaration), prepared.At(Declaration));
        Assert.Contains("Refusing to replace a linked", Publish().Stderr);
        File.Delete(PathOf(Declaration));
        Assert.Equal(0, Publish().Code);
        Assert.Contains("accepts only --check", Publish("--framework", "net8.0").Stderr);
        File.WriteAllText(prepared.At(Declaration), "# invalid preparation\n");
        Assert.Contains("Invalid prepared sync outputs", Publish().Stderr);
        Assert.Equal(expected, Snapshot(Outputs));
    }

    private (int Code, string Stdout, string Stderr) Prepare(string[] sources, string output, string mappings = "-", string stage = "-", string? bindings = null, params string[] flags)
    {
        string directory = Path.GetDirectoryName(output)!;
        string paths = Path.Combine(directory, "paths.params");
        string inputs = Path.Combine(directory, "inputs.json");
        File.WriteAllText(paths, string.Concat(sources.Select(path => path + "\n")));
        File.WriteAllText(inputs, bindings ?? """{"inputs":[],"packages":[],"packageLock":null}""");
        return Run(Dotnet, [Runner, "prepare", paths, output, stage, inputs, mappings, SelectedSdk, App, "--configuration", "Release", .. flags], Root);
    }

    [Fact]
    public void PreparedSourcesPreserveGlobsAndIgnoreUndeclaredFiles()
    {
        const string directory = "LongDirectoryPrefix/Sources";
        Directory.CreateDirectory(PathOf(directory));
        for (int i = 0; i < 40; i++)
            Write($"{directory}/Source{i:00}.cs", $"public class Source{i:00} {{}}");
        Write($"{directory}/With space.cs", "public class WithSpace {}");
        string[] sources = [App, "Program.cs", .. Directory.GetFiles(PathOf(directory)).Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/'))];
        var original = Snapshot(sources);
        foreach (var defaults in new[] { "{}", """{"preparedRestore":true,"compileGlobs":["LongDirectoryPrefix/Sources/*.cs"]}""" })
        {
            using var scratch = new TemporaryFolder();
            string output = scratch.At("prepared");
            string mappings = scratch.At("mappings.json");
            File.WriteAllText(mappings, "{\"projectDefaults\":" + defaults + "}");
            Sync(flags: ["--mappings", mappings]);
            var expected = Snapshot(Outputs);
            foreach (string name in Outputs)
                File.Delete(PathOf(name));
            Write("Undeclared.cs", "#error Not a sync input");
            var result = Prepare(sources, output, mappings);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            Assert.Equal(expected, Directory.GetFileSystemEntries(output).ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes));
            Assert.All(Outputs, name => Assert.False(Path.Exists(PathOf(name))));
            Assert.Equal(original, Snapshot(sources));
            File.Delete(PathOf("Undeclared.cs"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContractOnlyPreparationMatchesFullGeneration(bool preparedRestore)
    {
        Write("Library/Library.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        Write("Library/Code.cs", "public class Library {}");
        Write(App, Read(App).Replace("</Project>", """<ItemGroup><Compile Remove="Library/**/*.cs" /><ProjectReference Include="Library/Library.csproj" /></ItemGroup></Project>"""));
        using var scratch = new TemporaryFolder();
        string mappings = scratch.At("mappings.json");
        File.WriteAllText(mappings, preparedRestore ? """{"projectDefaults":{"preparedRestore":true}}""" : "{}");
        string[] sources = [App, "Program.cs", "Library/Library.csproj", "Library/Code.cs"];
        string full = scratch.At("full");
        string contractOnly = scratch.At("contract-only");
        var result = Prepare(sources, full, mappings);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        result = Prepare(sources, contractOnly, mappings, flags: ["--contract-only"]);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        Assert.Equal(File.ReadAllBytes(Path.Combine(full, Contract)), File.ReadAllBytes(Path.Combine(contractOnly, Contract)));
        Assert.Equal([Contract], Directory.GetFileSystemEntries(contractOnly).Select(Path.GetFileName).ToArray());
        Assert.True(File.Exists(Path.Combine(full, Declaration)));

        // JSON-only preparation leaves an unrelated authored sidecar alone.
        string sidecar = Path.Combine(contractOnly, Declaration);
        File.WriteAllText(sidecar, "# authored\n");
        Assert.Equal(0, Prepare(sources, contractOnly, mappings, flags: ["--contract-only"]).Code);
        Assert.Equal("# authored\n", File.ReadAllText(sidecar));
        File.WriteAllText(Path.Combine(contractOnly, Contract), "{}");
        result = Prepare(sources, contractOnly, mappings, flags: ["--contract-only"]);
        Assert.Contains("Refusing to overwrite an authored", result.Stderr);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(contractOnly, Contract)));
        File.Delete(Path.Combine(contractOnly, Contract));
        File.CreateSymbolicLink(Path.Combine(contractOnly, Contract), Path.Combine(full, Contract));
        result = Prepare(sources, contractOnly, mappings, flags: ["--contract-only"]);
        Assert.Contains("Refusing to replace a linked", result.Stderr);

        // Planner validation is required even when its Starlark is not rendered.
        File.WriteAllText(mappings, """{"partitioning":{"maxPartitions":0}}""");
        result = Prepare(sources, scratch.At("invalid"), mappings, flags: ["--contract-only"]);
        Assert.Contains("Invalid partitioning limits", result.Stderr);
        Assert.False(File.Exists(scratch.At("invalid/" + Contract)));
    }

    [Fact]
    public void PreparedSourcesRejectInvalidLists()
    {
        string output = PathOf("prepared");
        Write(Declaration, "authored");
        foreach (string[] sources in new string[][] { [], ["../outside"], [App, App], [Declaration], ["missing.cs"] })
        {
            Assert.NotEqual(0, Prepare(sources, output).Code);
            Assert.False(Path.Exists(output));
        }
    }

    [Fact]
    public void PreparedStagingRejectsPathEscapeAndOverlaps()
    {
        foreach (string[] paths in new string[][] { ["../outside"], ["same", "same"], ["parent", "parent/child"] })
        {
            var runfiles = paths.Select(path => new { path, file = PathOf("Program.cs") });
            Write("stage.json", JsonSerializer.Serialize(runfiles));
            using var temp = new TemporaryFolder();
            var result = Prepare([App, "Program.cs"], temp.At("prepared"), stage: PathOf("stage.json"));
            Assert.NotEqual(0, result.Code);
            Assert.Contains(paths.Length == 1 ? "safe relative input path" : "Overlapping sync staging paths", result.Stderr);
        }
    }

    [Fact]
    public void PreparedTreeMaterializesProjectionAndRejectsAuthoredLinks()
    {
        const string relative = "bazel-out/bin/producer";
        string original = PathOf("execroot", relative);
        string projected = PathOf(relative);
        Directory.CreateDirectory(Path.Combine(original, "nested"));
        Directory.CreateDirectory(Path.Combine(projected, "nested"));
        string[] names = ["Code.cs", "nested/metadata.txt"];
        foreach (string name in names)
        {
            string file = Path.Combine(original, name);
            File.WriteAllText(file, "// declared artifact");
            File.CreateSymbolicLink(Path.Combine(projected, name), file);
        }
        Write("single.txt", "public class FromFile {}");
        Write("tree-stage.json", JsonSerializer.Serialize(new[]
        {
            new { path = "producer", file = relative, tree = true },
            new { path = "single", file = "single.txt", tree = false }
        }));
        const string inputs = """
            {"inputs":[{"path":"inputs","label":"@producer//:tree","runfile":"producer","directory":true},
                       {"path":"Extra.cs","label":"@producer//:single","runfile":"single"}],"packages":[]}
            """;

        void Stage(string? failure = null)
        {
            using var temp = new TemporaryFolder();
            var output = temp.At("prepared");
            var result = Prepare([App, "Program.cs"], output, stage: PathOf("tree-stage.json"), bindings: inputs);
            if (failure != null)
            {
                Assert.NotEqual(0, result.Code);
                Assert.Contains(failure, result.Stderr);
                return;
            }
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            var graph = JsonNode.Parse(File.ReadAllText(Path.Combine(output, Contract)))!;
            Assert.Equal(["inputs/Code.cs", "inputs/nested/metadata.txt"], Strings(graph["InputTrees"]!["inputs"]!["Files"]));
            Assert.Contains("Extra.cs", Strings(Configuration(graph)["Inputs"]));
        }

        Stage();
        foreach (var name in names)
            Assert.NotNull(new FileInfo(Path.Combine(projected, name)).LinkTarget);
        Write("outside.txt", "undeclared");
        string source = Path.Combine(original, "Code.cs");
        string link = Path.Combine(projected, "Code.cs");
        File.Delete(source);
        File.CreateSymbolicLink(source, PathOf("outside.txt"));
        Stage("tree symlinks are unsupported");
        File.Delete(source);
        File.WriteAllText(source, "declared artifact");
        File.Delete(link);
        File.CreateSymbolicLink(link, PathOf("outside.txt"));
        Stage("tree symlinks are unsupported");
        File.Delete(link);
        File.CreateSymbolicLink(link, source);
        string nested = Path.Combine(original, "nested");
        Directory.Move(nested, PathOf("outside-directory"));
        Directory.CreateSymbolicLink(nested, PathOf("outside-directory"));
        Stage("tree directory symlinks are unsupported");
    }

    [Fact]
    public void AnalyzerDiscoveryStaysInsideWorkspace()
    {
        Write("workspace/App.csproj", Project);
        Write("workspace/Program.cs", "System.Console.WriteLine(1);");
        Write(".editorconfig", "[*.cs]\ndotnet_diagnostic.CA1822.severity = none\n");
        Write(".globalconfig", "is_global = true\n");
        Write("workspace/.editorconfig", "root = true\n[*.cs]\ndotnet_diagnostic.CA1822.severity = error\n");
        Write("workspace/.globalconfig", "is_global = true\n");
        Write("workspace/Nested/Code.cs", "public class Nested {}");
        Write("workspace/Nested/.editorconfig", "[*.cs]\ndotnet_diagnostic.CA1822.severity = warning\n");

        (int Code, string Stdout, string Stderr) Discover(params string[] flags) =>
            Run(Dotnet, [Runner, PathOf("workspace"), SelectedSdk, App, .. flags]);
        var result = Discover();
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        string[] inputs = Strings(Configuration(JsonNode.Parse(Read("workspace/" + Contract))!)["Inputs"]);
        foreach (var file in new[] { ".editorconfig", ".globalconfig", "Nested/.editorconfig" })
            Assert.Contains(file, inputs);
        Assert.DoesNotContain(inputs, path => path.StartsWith("../", StringComparison.Ordinal));
        Assert.Equal(0, Discover("--check").Code);
        Write("workspace/App.csproj", Project.Replace("</Project>",
            """<ItemGroup><EditorConfigFiles Include="../.editorconfig" /></ItemGroup></Project>"""));
        result = Discover();
        Assert.NotEqual(0, result.Code);
        Assert.Contains("outside workspace", result.Stdout + result.Stderr);
    }
}
