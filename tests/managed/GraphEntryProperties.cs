using System.Text.Json.Nodes;
using RulesMSBuild;

public abstract class RawGraphFixture : ToolFixture
{
    protected const string Manifest = "graph.generated.json";
    protected internal static string Assemble(TemporaryFolder folder, string source, string template)
    {
        File.Copy(Path.Combine(Repository, source), folder.At("Program.cs"));
        File.Copy(Path.Combine(Repository, template), folder.At("Driver.csproj"));
        BuildDotnetProject(folder.At("Driver.csproj"));
        return folder.At("bin/Release/net11.0/Driver.dll");
    }

    protected internal static string RawDriver(TemporaryFolder folder) => Assemble(folder,
        "tests/graph_build/upstream/RuntimeRawGraph.cs.txt", "tests/graph_build/upstream/RuntimeRawGraph.csproj.txt");

    protected void ClearProducts(params string[] projects)
    {
        foreach (string project in projects)
            RemoveDirectories(Path.Combine(project, "bin"), Path.Combine(project, "obj/Release"));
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
            Json("mapping.json", new { entryProperties = entries, projectDefaults = defaults, projects });
            var result = DotnetRun([Runner, Root, SelectedSdk, a, b, "--framework", "net11.0", "--mappings", PathOf("mapping.json")]);
            if (error != null)
            {
                result.Reject(error);
                return new JsonObject();
            }
            result.Check();
            return ReadJson(Manifest);
        }
        string[] action = [GraphRunner, "action", Root, PathOf(Manifest), PathOf("report.json")];
        void Build()
        {
            ClearProducts("A", "B", "Common");
            Command(action);
            Assert.Equal(5, ReadJson("report.json")["evaluatedProjects"]!.GetValue<int>());
            foreach (var (name, framework) in new[] { ("A", "net11.0"), ("B", entries[b]!["TargetFramework"]!.ToString()) })
                foreach (string ext in new[] { "dll", "pdb" })
                {
                    string path = $"bin/Release/{framework}/Common.{ext}";
                    Assert.Equal(Bytes("Common", path), Bytes(name, path));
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
        EqualJson(entries, graph["EntryProperties"]);
        EqualJson(new JsonArray("empty-input"), graph["InputDirectories"]);
        var variants = graph["Projects"]!.AsObject().SelectMany(p => p.Value!["Configurations"]!.AsArray());
        Assert.Equal(4, variants.Count(v => v!["OutputDirectories"]!.AsArray().Count > 0));
        Build();
        string Hash(string project, string framework = "net11.0") => FileDigests.Sha256Lower(PathOf($"{project}/bin/Release/{framework}/{project}.dll"));
        string[] Products() => [Hash("A"), Hash("B", windows), Hash("Common"), Hash("Common", windows)];
        var baseline = Products();
        using var driver = new TemporaryFolder();
        ClearProducts("A", "B", "Common");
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
        EqualJson(new JsonArray("empty-input"), combined["InputDirectories"]);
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
        Json(Manifest, stale);
        ClearProducts("A", "B", "Common");
        DotnetRun(action).Reject("require graph contract version 6");
        entries[a]!["QualificationChoice"] = "FLAVOR_A";
        entries[b]!["QualificationChoice"] = "FLAVOR_B";
        var before = Bytes("graph.generated.bzl");
        Generate("ambiguous across configured nodes");
        Assert.Equal(before, Bytes("graph.generated.bzl"));
    }
}
