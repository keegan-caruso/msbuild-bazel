using System.Text.Json.Nodes;
using RulesMSBuild;

public abstract class RawGraphFixture : ToolFixture
{
    protected const string Manifest = "graph.generated.json";
    protected internal static string Assemble(TemporaryFolder folder, string source, string template)
    {
        File.Copy(Path.Combine(Repository, source), folder.At("Program.cs"));
        File.Copy(Path.Combine(Repository, template), folder.At("Driver.csproj"));
        Command("build", folder.At("Driver.csproj"), "-c", "Release", "-p:UseSharedCompilation=false");
        return folder.At("bin/Release/net11.0/Driver.dll");
    }

    protected internal static string RawDriver(TemporaryFolder folder) => Assemble(folder,
        "tests/graph_build/upstream/RuntimeRawGraph.cs.txt", "tests/graph_build/upstream/RuntimeRawGraph.csproj.txt");

    protected void ClearProducts(params string[] projects)
    {
        foreach (string project in projects)
            foreach (string tree in new[] { "bin", "obj/Release" })
                if (Directory.Exists(PathOf(project, tree))) Directory.Delete(PathOf(project, tree), true);
    }
}

public sealed class GraphEntryProperties : RawGraphFixture
{
    [Fact]
    public void MixedFrameworksRetainConfiguredDependencyIdentity()
    {
        const string a = "A/A.csproj", b = "B/B.csproj", windows = "net11.0-windows";
        Directory.CreateDirectory(PathOf("empty-input"));
        foreach (string name in new[] { "A", "B", "Common" })
        {
            string tfm = name == "A" ? "<TargetFramework>net11.0</TargetFramework>" : "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>";
            string reference = name == "Common" ? "" : """<ItemGroup><ProjectReference Include="../Common/Common.csproj"/></ItemGroup>""";
            Write($"{name}/{name}.csproj", $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>{tfm}</PropertyGroup>{reference}</Project>""");
            Write($"{name}/Code.cs", name == "Common" ? "public class Common { public const int Value = 11; }" : $"public class {name} {{ public static int Value => Common.Value; }}");
        }

        var entries = new JsonObject { [a] = new JsonObject(), [b] = new JsonObject { ["TargetFramework"] = windows } };
        var projects = new JsonObject();
        JsonNode Generate(string? error = null, bool scratch = false)
        {
            var defaults = new JsonObject { ["inputDirectories"] = new JsonArray("empty-input") };
            if (scratch) defaults["temporaryDirectories"] = new JsonArray("$(IntermediateOutputPath)temporary");
            Write("mapping.json", System.Text.Json.JsonSerializer.Serialize(new { entryProperties = entries, projectDefaults = defaults, projects }));
            var result = Run(Dotnet, [Runner, Root, SelectedSdk, a, b, "--framework", "net11.0", "--mappings", PathOf("mapping.json")]);
            if (error != null)
            {
                Assert.NotEqual(0, result.Code);
                Assert.Contains(error, result.Stderr);
                return new JsonObject();
            }
            Assert.True(result.Code == 0, result.Stderr);
            return JsonNode.Parse(Read(Manifest))!;
        }
        void Clean() => ClearProducts("A", "B", "Common");
        string[] action = [GraphRunner, "action", Root, PathOf(Manifest), PathOf("report.json")];
        void Build()
        {
            Clean();
            Command(action);
            Assert.Equal(5, JsonNode.Parse(Read("report.json"))!["evaluatedProjects"]!.GetValue<int>());
            foreach (var (name, framework) in new[] { ("A", "net11.0"), ("B", entries[b]!["TargetFramework"]!.ToString()) })
                foreach (string ext in new[] { "dll", "pdb" })
                {
                    string path = $"bin/Release/{framework}/Common.{ext}";
                    Assert.Equal(File.ReadAllBytes(PathOf("Common", path)), File.ReadAllBytes(PathOf(name, path)));
                }
        }

        Generate("Ambiguous graph dependency copy");
        foreach (string name in new[] { "A", "B" })
        {
            var copies = new JsonObject();
            foreach (string folder in new[] { "", "publish/" })
                foreach (string ext in new[] { "dll", "pdb", "xml" })
                    copies[$"{name}/bin/Release/$(TargetFramework)/{folder}Common.{ext}"] = $"Common/bin/Release/$(TargetFramework)/Common.{ext}";
            projects[$"{name}/{name}.csproj"] = new JsonObject { ["referenceBoundary"] = true, ["dependencyCopies"] = copies };
        }
        var graph = Generate();
        Assert.Equal(6, graph["Version"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(entries, graph["EntryProperties"]));
        Assert.True(JsonNode.DeepEquals(new JsonArray("empty-input"), graph["InputDirectories"]));
        var variants = graph["Projects"]!.AsObject().SelectMany(p => p.Value!["Configurations"]!.AsArray());
        Assert.Equal(4, variants.Count(v => v!["OutputDirectories"]!.AsArray().Count > 0));
        Build();
        string Hash(string project, string framework = "net11.0") => FileDigests.Sha256Lower(PathOf($"{project}/bin/Release/{framework}/{project}.dll"));
        string[] Products() => [Hash("A"), Hash("B", windows), Hash("Common"), Hash("Common", windows)];
        var baseline = Products();
        using var driver = new TemporaryFolder();
        Clean();
        Command(RawDriver(driver), Root, PathOf(Manifest), "build");
        Assert.Equal(baseline, Products());
        Build();
        Assert.Equal(baseline, Products());
        entries[b]!["TargetFramework"] = "net11.0";
        Generate();
        Build();
        Assert.Equal(baseline[0], Hash("A"));
        Assert.NotEqual(baseline[1], Hash("B"));
        var combined = Generate(scratch: true);
        Assert.Equal(6, combined["Version"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(new JsonArray("empty-input"), combined["InputDirectories"]));
        Assert.Equal(4, combined["TemporaryDirectories"]!.AsArray().Count);
        Build();
        Build();
        foreach (string key in new[] { "PathMap", "RestoreSources", "MSBuildSDKsPath", "UseSharedCompilation", "Deterministic", "NetCoreSdkRoot" })
        {
            entries[a]![key] = "forbidden";
            Generate("graph entry property");
            entries[a]!.AsObject().Remove(key);
        }
        entries["Unselected.csproj"] = new JsonObject { ["TargetFramework"] = "net11.0" };
        Generate("selected graph root");
        entries.Remove("Unselected.csproj");
        entries[b]!["targetframework"] = "ambiguous";
        Generate("graph entry property");
        entries[b]!.AsObject().Remove("targetframework");
        var stale = Generate();
        stale["Version"] = 4;
        Write(Manifest, stale.ToJsonString());
        Clean();
        var failure = Run(Dotnet, action);
        Assert.NotEqual(0, failure.Code);
        Assert.Contains("require graph contract version 6", failure.Stderr);
        entries[a]!["QualificationChoice"] = "FLAVOR_A";
        entries[b]!["QualificationChoice"] = "FLAVOR_B";
        var before = File.ReadAllBytes(PathOf("graph.generated.bzl"));
        Generate("ambiguous across configured nodes");
        Assert.Equal(before, File.ReadAllBytes(PathOf("graph.generated.bzl")));
    }
}
