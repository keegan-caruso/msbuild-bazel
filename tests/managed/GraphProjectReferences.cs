using System.Text.Json.Nodes;

public sealed class GraphReferenceRoles : GraphFixture
{
    [Fact]
    public void AliasesAndNonCopyingReferencesSurviveFreshBuilds()
    {
        Write("Directory.Build.props", Read("Directory.Build.props").Replace("</PropertyGroup>", "<DisableTransitiveProjectReferences>true</DisableTransitiveProjectReferences></PropertyGroup>"));
        Write("P1/P1.csproj", Read("P1/P1.csproj").Replace("Include=\"../P0/P0.csproj\"", "Include=\"../P0/P0.csproj\" Aliases=\"Hidden\" Private=\"false\""));
        Write("P0/Code.cs", "public class P0 { public const int Value = 1; }");
        Write("P1/Code.cs", "extern alias Hidden; public class P1 { public static int Value() => Hidden::P0.Value; }");
        Command(Runner, Root, SelectedSdk, "P2/P2.csproj");
        void Check(int expected)
        {
            Clean(true);
            var result = GraphAction();
            result.Check();
            Assert.Equal(3, ReadJson("report.json")["evaluatedProjects"]!.GetValue<int>());
            Assert.False(File.Exists(PathOf("P1/bin/Release/net11.0/P0.dll")));
            Assert.False(File.Exists(PathOf("P2/bin/Release/net11.0/P0.dll")));
            Execute(expected);
        }
        Check(1);
        Check(1);
        Write("P0/Code.cs", "public class P0 { public const int Value = 2; }");
        Check(2);
        Check(2);
    }
}

public sealed class GraphAnalyzers : GraphFixture
{
    public GraphAnalyzers() : base(0) { }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DependencyAnalyzersNeverReuseStaleBinOutputs(bool projectReference)
    {
        string references = string.Concat(new[] { "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp" }.Select(name => $"""<Reference Include="{name}" HintPath="$(MSBuildBinPath)/Roslyn/bincore/{name}.dll" Private="false" />"""));
        Write("Generator/Generator.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup>""" + references + """<None Include="$(OutputPath)$(AssemblyName).dll" Pack="true" /></ItemGroup></Project>""");
        void Code(int value) => Write("Generator/Code.cs", "using Microsoft.CodeAnalysis; [Generator] public class Generate : ISourceGenerator { public void Initialize(GeneratorInitializationContext context) {} public void Execute(GeneratorExecutionContext context) { context.AddSource(\"Value.g.cs\", \"public static class Value { public static int Number => " + value + "; }\"); }}");
        Code(1);
        string analyzer = projectReference ? """<ProjectReference Include="../Generator/Generator.csproj" ReferenceOutputAssembly="false" OutputItemType="Analyzer" />""" : """<ProjectReference Include="../Generator/Generator.csproj" ReferenceOutputAssembly="false" /><Analyzer Include="../Generator/bin/Release/net11.0/Generator.dll" />""";
        Write("App/App.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup>""" + analyzer + "</ItemGroup></Project>");
        Write("App/Code.cs", "System.Console.WriteLine(Value.Number);");
        void SyncAnalyzer(params string[] flags) => Command([Runner, Root, SelectedSdk, "App/App.csproj", .. flags]);
        SyncAnalyzer();
        var graph = ReadJson("graph.generated.json");
        Assert.DoesNotContain(graph["Projects"]!.AsObject().SelectMany(p => p.Value!["Configurations"]!.AsArray()).SelectMany(c => c!["Inputs"]!.AsArray()), p => p!.GetValue<string>().Contains("/bin/", StringComparison.Ordinal));
        void Check(int value)
        {
            Clean(true);
            Build("action", manifest: "graph.generated.json", projects: 2);
            Assert.Equal(value.ToString(), Command(PathOf("App/bin/Release/net11.0/App.dll")));
        }
        Check(1);
        Check(1);
        SyncAnalyzer("--check");
        Code(2);
        Check(2);
        Check(2);
        Write("Generator/external.dll", "undeclared assembly");
        Write("Generator/Generator.csproj", Read("Generator/Generator.csproj").Replace("$(MSBuildBinPath)/Roslyn/bincore/Microsoft.CodeAnalysis.dll", "$(MSBuildProjectDirectory)/external.dll"));
        DotnetRun([Runner, Root, SelectedSdk, "App/App.csproj"]).Reject("SDK/package-owned or label-bound assembly references");
    }
}

public sealed class GraphMeasurements : GraphFixture
{
    [Fact]
    public void RawGraphPreservesDuplicateReferenceRolesAndDependencyOrder()
    {
        using var driver = new TemporaryFolder();
        string raw = RawGraphFixture.RawDriver(driver);
        JsonNode Measure(string operation)
        {
            Json("contract.json", Contract);
            Command(raw, Root, PathOf("contract.json"), operation, driver.At("report.json"));
            return JsonNode.Parse(File.ReadAllText(driver.At("report.json")))!;
        }

        var projects = Contract["Projects"]!.AsObject();
        foreach (var project in projects) project.Value!["ReferenceBoundary"] = true;
        Contract["Properties"]!["DisableTransitiveProjectReferences"] = "true";
        const string middle = "P1/P1.csproj";
        string original = Read(middle);
        foreach (string metadata in new[] { "", "ReferenceOutputAssembly=\"false\"", "OutputItemType=\"Probe\"", "Targets=\"Build\"" })
        {
            Write(middle, original.Replace("</Project>", $"""<ItemGroup><ProjectReference Include="../P0/./P0.csproj" {metadata} /></ItemGroup></Project>"""));
            var result = Measure("reference-work");
            Assert.True((bool)result["rolesEqual"]!);
            Assert.Equal(1, (int)result["duplicateAuthoredPaths"]!);
            Assert.Equal(3, (int)result["compiledNodes"]!);
            Assert.Equal(metadata.Length == 0 ? 0 : 1, (int)result["implementationReferences"]!);
        }
        Write(middle, original);

        void CheckOrder(int direct, int transitive)
        {
            foreach (var (disable, records) in new[] { ("true", direct), ("false", transitive) })
            {
                Contract["Properties"]!["DisableTransitiveProjectReferences"] = disable;
                var result = Measure("dependency-order");
                Assert.True((bool)result["orderEqual"]!);
                Assert.Equal(records, (int)result["orderedRecords"]!);
            }
        }
        CheckOrder(5, 6);
        const string entry = "P2/P2.csproj", leaf = "P0/P0.csproj";
        Write("Branch/Branch.csproj", original);
        Write("Branch/Code.cs", "public class Branch { public static int Value() => P0.Value(); }");
        Write(entry, Read(entry).Replace("</Project>", """<ItemGroup><ProjectReference Include="../Branch/Branch.csproj"/></ItemGroup></Project>"""));
        projects["Branch/Branch.csproj"] = JsonNode.Parse(projects[middle]!.ToJsonString().Replace("P1", "Branch"));
        Command("restore", PathOf(entry), "--source", Root, "-p:NuGetAudit=false");
        CheckOrder(9, 10);

        projects.Remove("Branch/Branch.csproj");
        Write(entry, Read(entry).Replace("""<ItemGroup><ProjectReference Include="../Branch/Branch.csproj"/></ItemGroup>""", ""));
        Write(leaf, Read(leaf).Replace("<TargetFramework>net11.0</TargetFramework>", "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>"));
        Contract["Version"] = 2;
        Contract["Entries"] = new JsonArray(leaf, entry);
        var producer = projects[leaf]!;
        producer["OutputDirectories"] = new JsonArray();
        producer["ReferenceBoundary"] = false;
        var configurations = new JsonArray();
        foreach (string framework in new[] { "", "net11.0", "net11.0-windows" })
            configurations.Add(new JsonObject
            {
                ["Properties"] = new JsonObject { ["TargetFramework"] = framework },
                ["Inputs"] = new JsonArray(),
                ["ReferenceBoundary"] = framework.Length > 0,
                ["OutputDirectories"] = framework.Length == 0 ? new JsonArray() : new JsonArray($"P0/bin/Release/{framework}", $"P0/obj/Release/{framework}")
            });
        producer["Configurations"] = configurations;
        var configured = Measure("dependency-order");
        Assert.True((bool)configured["orderEqual"]!);
        Assert.Equal(5, (int)configured["configuredNodes"]!);
        Assert.Equal(4, (int)configured["compiledNodes"]!);
        Assert.True((int)configured["coordinatorConsumers"]! > 0);
    }
}
