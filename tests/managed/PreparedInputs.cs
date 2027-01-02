using System.Text.Json.Nodes;
using RulesMSBuild;

public sealed class PreparedInputs : ContractFixture
{
    [Fact]
    public void PrivateQualificationReproducesDeclarations()
    {
        Sync(flags: Qualify);
        var expected = TakeOutputs();
        Sync(flags: Qualify);
        Assert.Equal(expected, Snapshot(Outputs));
    }

    [Fact]
    public void PreparedPublicationChecksBothOutputsAndRejectsLinks()
    {
        Sync();
        using var prepared = new TemporaryFolder();
        var expected = Snapshot(Outputs);
        foreach (var (name, content) in expected)
            File.WriteAllBytes(prepared.At(name), content);

        ToolResult Publish(params string[] flags) =>
            DotnetRun([Runner, "publish", prepared.Root, Root, .. flags]);

        Assert.Equal(0, Publish("--check").Code);
        foreach (string name in Outputs)
            Write(name, Read(name).Replace("\n", "\r\n"));
        Assert.NotEqual(0, Publish("--check").Code);
        Assert.Equal(0, Publish().Code);
        Assert.Equal(expected, Snapshot(Outputs));
        Write(Bzl, "# authored file\n");
        var result = Publish();
        result.Reject("Refusing to overwrite");
        Assert.Equal(expected[Contract], Bytes(Contract));
        File.Delete(PathOf(Bzl));
        File.CreateSymbolicLink(PathOf(Bzl), prepared.At(Bzl));
        Assert.Contains("Refusing to replace a linked", Publish().Stderr);
        File.Delete(PathOf(Bzl));
        Assert.Equal(0, Publish().Code);
        Assert.Contains("accepts only --check", Publish("--framework", "net8.0").Stderr);
        File.WriteAllText(prepared.At(Bzl), "# invalid preparation\n");
        Assert.Contains("Invalid prepared sync outputs", Publish().Stderr);
        Assert.Equal(expected, Snapshot(Outputs));
    }

    [Fact]
    public void PreparedSourcesPreserveGlobsAndIgnoreUndeclaredFiles()
    {
        SourceGroup();
        Write($"{Sources}/With space.cs", "public class WithSpace {}");
        string[] sources = [App, "Program.cs", .. Directory.GetFiles(PathOf(Sources)).Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/'))];
        var original = Snapshot(sources);
        foreach (var defaults in new[] { "{}", """{"preparedRestore":true,"compileGlobs":["LongDirectoryPrefix/Sources/*.cs"]}""" })
        {
            using var scratch = new TemporaryFolder();
            string output = scratch.At("prepared");
            string mappings = scratch.At("mappings.json");
            File.WriteAllText(mappings, "{\"projectDefaults\":" + defaults + "}");
            Sync(flags: ["--mappings", mappings]);
            var expected = TakeOutputs();
            Write(Sources + "/Undeclared.cs", "#error Not a sync input");
            Write(Sources + "/BUILD.bazel", Package);
            Prepare(sources, output, mappings).Check();
            Assert.Equal(expected, Directory.GetFileSystemEntries(output).ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes));
            Assert.All(Outputs, name => Assert.False(Path.Exists(PathOf(name))));
            Assert.Equal(original, Snapshot(sources));
            Delete(Sources + "/Undeclared.cs");
            Delete(Sources + "/BUILD.bazel");
        }
    }

    [Fact]
    public void PreparedRecursiveGlobsRespectDeclaredPackageBoundaries()
    {
        using var scratch = new TemporaryFolder();
        string mappings = scratch.At("mappings.json");
        File.WriteAllText(mappings, """{"projectDefaults":{"compileGlobs":["src/**/*.cs"]}}""");
        const string marker = "src/nested/BUILD";
        Write(marker, Package);
        Write("src/Code.cs", "public class Code {}");
        string[] inputs = [App, "Program.cs", "src/Code.cs"];
        Prepare(inputs, scratch.At("prepared"), mappings, flags: ["--contract-only"]).Check();
        // Publication validates root-package labels during evaluation. A declared
        // contract reaches the separate recursive glob boundary check.
        Prepare([.. inputs, marker], scratch.At("publish"), mappings).Reject("Graph sync requires a root Bazel package");
        Prepare([.. inputs, marker], scratch.At("contract"), mappings, flags: ["--contract-only"])
            .Reject("Compile glob crosses a Bazel package: src/**/*.cs");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContractOnlyPreparationMatchesFullGeneration(bool preparedRestore)
    {
        AddLibrary("Library/**/*.cs");
        using var scratch = new TemporaryFolder();
        string mappings = scratch.At("mappings.json");
        File.WriteAllText(mappings, preparedRestore ? """{"projectDefaults":{"preparedRestore":true}}""" : "{}");
        string[] sources = [App, "Program.cs", "Library/Library.csproj", "Library/Code.cs"];
        string full = scratch.At("full");
        string contractOnly = scratch.At("contract-only");
        ToolResult PrepareOnly(string? output = null) => Prepare(sources, output ?? contractOnly, mappings, flags: ["--contract-only"]);
        Prepare(sources, full, mappings).Check();
        PrepareOnly().Check();
        Assert.Equal(File.ReadAllBytes(Path.Combine(full, Contract)), File.ReadAllBytes(Path.Combine(contractOnly, Contract)));
        Assert.Equal([Contract], Directory.GetFileSystemEntries(contractOnly).Select(Path.GetFileName).ToArray());
        Assert.True(File.Exists(Path.Combine(full, Bzl)));

        // JSON-only preparation leaves an unrelated authored sidecar alone.
        string sidecar = Path.Combine(contractOnly, Bzl);
        File.WriteAllText(sidecar, "# authored\n");
        PrepareOnly().Check();
        Assert.Equal("# authored\n", File.ReadAllText(sidecar));
        File.WriteAllText(Path.Combine(contractOnly, Contract), "{}");
        PrepareOnly().Reject("Refusing to overwrite an authored");
        Assert.Equal("{}", File.ReadAllText(Path.Combine(contractOnly, Contract)));
        File.Delete(Path.Combine(contractOnly, Contract));
        File.CreateSymbolicLink(Path.Combine(contractOnly, Contract), Path.Combine(full, Contract));
        PrepareOnly().Reject("Refusing to replace a linked");

        // Planner validation is required even when its Starlark is not rendered.
        File.WriteAllText(mappings, """{"partitioning":{"maxPartitions":0}}""");
        PrepareOnly(scratch.At("invalid")).Reject("Invalid partitioning limits");
        Assert.False(File.Exists(scratch.At("invalid/" + Contract)));
    }

    [Fact]
    public void OrdinaryLockFallbackIsIndependentOfStarlarkEmission()
    {
        const string inputs = """{"inputs":[],"packages":[],"packageLock":"//:empty"}""";
        using var scratch = new TemporaryFolder();
        byte[] Generate(string name, params string[] flags)
        {
            string output = scratch.At(name);
            var result = Prepare([App, "Program.cs"], output, bindings: inputs, flags: flags);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            return File.ReadAllBytes(Path.Combine(output, Contract));
        }
        var full = Generate("full");
        Assert.False(JsonNode.Parse(full)!["GroupRestoreEligible"]!.GetValue<bool>());
        Assert.Equal(full, Generate("contract-only", "--contract-only"));
    }

    [Fact]
    public void PrepareRejectsLegacySentinelsAndIncompleteInference()
    {
        using var scratch = new TemporaryFolder();
        var output = scratch.At("prepared");
        DotnetRun([Runner, "prepare", "paths.params", output, "-", "inputs.json", "-", SelectedSdk, App], Root)
            .Reject("--inputs");
        Prepare([App, "Program.cs"], output, flags: ["--infer-references"])
            .Reject("Reference inference requires prepared POSIX Sync");
        if (!OperatingSystem.IsWindows())
        {
            Prepare([App, "Program.cs"], output, flags: [.. Qualify, "--infer-references"])
                .Reject("Reference inference requires a default package lock");
        }
        Assert.False(File.Exists(Path.Combine(output, Contract)));
    }

    [Fact]
    public void PreparedSourcesRejectInvalidLists()
    {
        string output = PathOf("prepared");
        Write(Bzl, "authored");
        foreach (string[] sources in new string[][] { [], ["../outside"], [App, App], [Bzl], ["missing.cs"] })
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
            Json("stage.json", runfiles);
            using var temp = new TemporaryFolder();
            Prepare([App, "Program.cs"], temp.At("prepared"), stage: PathOf("stage.json"))
                .Reject(paths.Length == 1 ? "safe relative input path" : "Overlapping sync staging paths");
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
        Json("tree-stage.json", new[]
        {
            new { path = "producer", file = relative, tree = true },
            new { path = "single", file = "single.txt", tree = false }
        });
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
                result.Reject(failure);
                return;
            }
            result.Check();
            var graph = ReadJson(Path.Combine(output, Contract));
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

        ToolResult Discover(params string[] flags) =>
            DotnetRun([Runner, PathOf("workspace"), SelectedSdk, App, .. flags]);
        var result = Discover();
        result.Check();
        string[] inputs = Strings(Configuration(ReadJson("workspace/" + Contract))["Inputs"]);
        foreach (var file in new[] { ".editorconfig", ".globalconfig", "Nested/.editorconfig" })
            Assert.Contains(file, inputs);
        Assert.DoesNotContain(inputs, path => path.StartsWith("../", StringComparison.Ordinal));
        Assert.Equal(0, Discover("--check").Code);
        Write("workspace/App.csproj", Project.Replace("</Project>",
            """<ItemGroup><EditorConfigFiles Include="../.editorconfig" /></ItemGroup></Project>"""));
        result = Discover();
        Assert.NotEqual(0, result.Code);
        Assert.Contains("outside workspace", result.Output);
    }
}
