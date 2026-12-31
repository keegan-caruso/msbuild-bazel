using System.Text.Json.Nodes;

public sealed class GraphSync : GraphFixture
{
    private const string Entry = "P2/P2.csproj", Manifest = "graph.generated.json", Facade = "graph.generated.bzl";
    private void Generate(string? error = null, params string[] flags)
    {
        var result = Run(Dotnet, [Runner, Root, SelectedSdk, Entry, .. flags]);
        if (error == null) Assert.True(result.Code == 0, result.Stderr);
        else
        {
            Assert.NotEqual(0, result.Code);
            Assert.Contains(error, result.Stderr);
        }
    }

    [Fact]
    public void PreparedRestoreRequiresACompleteContractAndExcludesCompilerInputs()
    {
        Write("restore.settings", "declared Restore setting");
        string[] args = ["--mappings", PathOf("mapping.json")];
        var mapping = JsonNode.Parse("""{"projectDefaults":{"preparedRestore":true,"restoreInputs":["restore.settings"]}}""")!;
        Write("mapping.json", mapping.ToJsonString());
        Generate(null, args);
        var graph = JsonNode.Parse(Read(Manifest))!;
        var restore = graph["Restore"]!;
        var inputs = restore["Inputs"]!.AsArray().Select(x => x!.ToString()).ToHashSet();
        Assert.True(inputs.IsSupersetOf(graph["DefinitionDigests"]!.AsObject().Select(p => p.Key)));
        Assert.Contains("restore.settings", inputs);
        Assert.Contains(graph["SharedInputs"]!.AsArray(), p => p!.ToString() == "restore.settings");
        Assert.DoesNotContain(inputs, p => p.EndsWith(".cs", StringComparison.Ordinal));
        Assert.Equal(15, restore["Outputs"]!.AsArray().Count);
        string facade = Read(Facade);
        Assert.Contains("msbuild_graph_generated(", facade);
        Assert.DoesNotContain("msbuild_graph_restore", facade);
        string section = facade.Split("prepared_restore = struct(")[1];
        Assert.Contains("restore.settings", section);
        Assert.DoesNotContain("Code.cs", section);
        Generate(null, [.. args, "--check"]);
        mapping["projects"] = JsonNode.Parse("""{"P0/P0.csproj":{"preparedRestore":false,"restoreInputs":[]}}""");
        Write("mapping.json", mapping.ToJsonString());
        Generate("complete contract for every configuration", args);
        Write("mapping.json", "{}");
        Generate(null, args);
        Assert.Null(JsonNode.Parse(Read(Manifest))!["Restore"]);
        Assert.DoesNotContain("prepared_restore", Read(Facade));
    }

    [Fact]
    public void FreshnessAndDefinitionGuardsPrecedeRestore()
    {
        const string props = "Directory.Build.props", leaf = "P0/P0.csproj";
        const string inactive = """<Project><ItemGroup Condition="false"><Compile Include="$([System.Int32]::Parse('inactive-item-must-not-expand'))" /></ItemGroup></Project>""";
        Write(props, inactive);
        Generate();
        Generate(null, "--check");
        Write(props, inactive.Replace("false", "true"));
        Generate("inactive-item-must-not-expand");
        Write(props, inactive);
        var graph = JsonNode.Parse(Read(Manifest))!;
        Assert.Equal(2, (int)graph["Version"]!);
        var projects = graph["Projects"]!.AsObject();
        Assert.Equal(3, projects.Count);
        Assert.Equal([Entry], projects.Where(p => p.Value!["Configurations"]!.AsArray().Any(c => c!["PackOutputFiles"] != null)).Select(p => p.Key));
        Assert.DoesNotContain(Root, Read(Manifest));
        Write("P0/Extra.cs", "public class Extra {}");
        Generate("stale", "--check");
        Generate();
        Build("action", manifest: Manifest);
        Clean();
        Build("action", manifest: Manifest);
        Execute(1);
        Generate(null, "--check");

        string entry = Read(Entry);
        Write(Entry, entry.Replace("</Project>", """<Target Name="RestoreMarker" BeforeTargets="Restore"><WriteLinesToFile File="$(MSBuildProjectDirectory)/restore-ran.txt" Lines="ran"/></Target></Project>"""));
        Assert.Contains("Graph definition changed", Build("action", manifest: Manifest, success: false).ToString());
        Assert.False(File.Exists(PathOf("P2/restore-ran.txt")));
        Write(Entry, entry);
        string original = Read(leaf);
        Write(leaf, original.Replace("</Project>", """<Target Name="Custom" BeforeTargets="Build" /></Project>"""));
        Generate("custom targets/tasks");
        Write(leaf, original.Replace("</Project>", """<ItemGroup><PackageReference Include="Unknown" Version="1.0.0" /></ItemGroup></Project>"""));
        Generate("msbuild_sync.package_lock");
        Write(leaf, original);
        Write(Manifest, "{}");
        Generate("Refusing to overwrite");
    }

    [Fact]
    public void MultiTargetImportsBindCompilePlaceholdersInInnerBuilds()
    {
        RemoveDirectories("P0", "P1", "P2");
        Write("Library.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup></Project>""");
        Write("Directory.Build.targets", """
            <Project><ItemGroup>
              <Compile Include="Code.cs" /><Compile Include="Helper$(DefaultLanguageSourceExtension)" />
              <Compile Include="Outer.cs" Condition="'$(IsCrossTargetingBuild)' == 'true'" />
              <None Include="$(IntermediateOutputPath)outer-placeholder.txt" Condition="'$(IsCrossTargetingBuild)' == 'true'" />
            </ItemGroup></Project>
            """);
        foreach (string name in new[] { "Code", "Helper", "Outer" }) Write(name + ".cs", $"public class {name} {{}}");
        string[] command = [Runner, Root, SelectedSdk, "Library.csproj"];
        Command(command);
        using var staged = new TemporaryFolder();
        foreach (string name in new[] { "Library.csproj", "Directory.Build.targets", "Directory.Build.props", "Code.cs", "Helper.cs", "Outer.cs" })
            File.Copy(PathOf(name), staged.At(name));
        Command(GraphRunner, "action", staged.Root, PathOf(Manifest), staged.At("report.json"));
        // Both inner compilations and the outer coordinator are evaluated.
        Assert.Equal(3, (int)JsonNode.Parse(File.ReadAllText(staged.At("report.json")))!["evaluatedProjects"]!);
        foreach (var tfm in new[] { "net11.0", "net11.0-windows" })
            Assert.True(File.Exists(staged.At($"bin/Release/{tfm}/Library.dll")));
        File.Delete(PathOf("Helper.cs"));
        var missing = Run(Dotnet, command);
        Assert.NotEqual(0, missing.Code);
        Assert.Contains("Helper.cs", missing.Stderr);
        Assert.Contains("no project producer", missing.Stderr);
    }

    [Fact]
    public void EntryFrameworkDoesNotOverrideLibrary()
    {
        Write(Entry, Read(Entry).Replace("net11.0", "net11.0-windows"));
        Generate(null, "--framework", "net11.0-windows");
        Build("action", manifest: Manifest);
        Assert.Equal("1", Command(PathOf("P2/bin/Release/net11.0-windows/P2.dll")));
        Assert.True(File.Exists(PathOf("P1/bin/Release/net11.0/P1.dll")));
    }
}
