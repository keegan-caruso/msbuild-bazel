using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

public sealed class GraphReviewedDependencies : GraphFixture
{
    private readonly JsonObject mappings = new() { ["projectDefaults"] = new JsonObject { ["referenceBoundary"] = true } };
    private JsonNode Defaults => mappings["projectDefaults"]!;
    private JsonNode Generated => JsonNode.Parse(Read("graph.generated.json"))!;
    private string Review(bool success = true, params string[] flags)
    {
        Write("mapping.json", mappings.ToJsonString());
        var result = Run(Dotnet, [Runner, Root, SelectedSdk, "P2/P2.csproj", "--mappings", PathOf("mapping.json"), .. flags]);
        Assert.True((result.Code == 0) == success, result.Stdout + result.Stderr);
        return result.Stdout + result.Stderr;
    }
    private static JsonNode Documents(string path, string xml, string target) => JsonSerializer.SerializeToNode(new Dictionary<string, object>
    {
        [path] = new { sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(xml))), targets = new[] { target }, tasks = Array.Empty<string>(), inputs = Array.Empty<string>() }
    })!;
    private void Generator(int value) => Write("Generator/Code.cs", "using Microsoft.CodeAnalysis; [Generator] public class G : ISourceGenerator { public void Initialize(GeneratorInitializationContext c) {} public void Execute(GeneratorExecutionContext c) { c.AddSource(\"Generated.cs\", \"internal static class Generated { internal static int Value => " + value + "; }\"); }}");
    private void AddGenerator(string reference = "")
    {
        Write("Generator/Generator.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup>""" + reference + string.Concat(new[] { "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp" }.Select(name => $"""<Reference Include="{name}" HintPath="$(MSBuildBinPath)/Roslyn/bincore/{name}.dll" Private="false" />""")) + "</ItemGroup></Project>");
        Generator(10);
        Write("P1/P1.csproj", Read("P1/P1.csproj").Replace("</Project>", """<ItemGroup><ProjectReference Include="../Generator/Generator.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /></ItemGroup></Project>"""));
        Write("P1/Code.cs", "public class P1 { public static int Value() => P0.Value() + Generated.Value; }");
    }
    private Dictionary<string, string> Check(int value)
    {
        Clean(true);
        Build("action", manifest: "graph.generated.json", projects: Generated["Projects"]!.AsObject().Sum(p => p.Value!["Configurations"]!.AsArray().Count));
        Execute(value);
        return Snapshot();
    }

    [Fact]
    public void ReviewedPackagesTargetsAndImplementationEdges()
    {
        Write("packages/fixture.build/1.0.0/Fixture.Build.nuspec", "<package><metadata><id>Fixture.Build</id><version>1.0.0</version><authors>fixture</authors><description>fixture</description></metadata></package>");
        Write("packages/fixture.build/1.0.0/buildTransitive/Fixture.Build.targets", """<Project><Target Name="PackageMarker" BeforeTargets="CoreCompile"><WriteLinesToFile File="$(IntermediateOutputPath)package-marker.txt" Lines="qualified" Overwrite="true" /></Target></Project>""");
        Directory.CreateDirectory(PathOf(".package-source"));
        ZipFile.CreateFromDirectory(PathOf("packages/fixture.build/1.0.0"), PathOf(".package-source/fixture.build.1.0.0.nupkg"));
        File.Copy(PathOf(".package-source/fixture.build.1.0.0.nupkg"), PathOf("packages/fixture.build/1.0.0/fixture.build.1.0.0.nupkg"));
        Write("inputs.json", """{"Inputs":[],"PackageLock":":packages","Packages":[{"Id":"Fixture.Build","Version":"1.0.0","Runfile":"fixture.build/1.0.0"}]}""");
        AddGenerator();
        Write("P1/P1.csproj", Read("P1/P1.csproj").Replace("</Project>", """<ItemGroup><PackageReference Include="Fixture.Build" Version="1.0.0" /></ItemGroup></Project>"""));
        const string targets = """<Project><Target Name="ReviewedTarget" BeforeTargets="CoreCompile"><WriteLinesToFile File="$(IntermediateOutputPath)reviewed.txt" Lines="@(ProjectReference)" Overwrite="true" /></Target></Project>""";
        Write("Directory.Build.targets", targets);
        Defaults["documents"] = Documents("Directory.Build.targets", targets, "ReviewedTarget");
        Defaults.AsObject().Remove("referenceBoundary");
        void SyncPackages() => Review(true, "--package-build", "--inputs", PathOf("inputs.json"), "--runfiles", PathOf("packages"));
        SyncPackages();
        Assert.False(Generated["Projects"]!["P2/P2.csproj"]!["Configurations"]![0]!["ReferenceBoundary"]!.GetValue<bool>());
        Defaults["referenceBoundary"] = true;
        SyncPackages();
        Assert.Equal(3, Generated["Version"]!.GetValue<int>());
        Assert.All(Generated["Projects"]!.AsObject().SelectMany(p => p.Value!["Configurations"]!.AsArray()), c => Assert.True(c!["ReferenceBoundary"]!.GetValue<bool>()));
        Check(11);
        Check(11);
        Write("P0/Code.cs", "public class P0 { public static int Value() => 2; }");
        EqualOutputs(Check(12), Check(12));
        Write("P0/Code.cs", "public class P0 { public static int Value() => 2; public static int Added() => 3; }");
        EqualOutputs(Check(12), Check(12));
        Generator(20);
        EqualOutputs(Check(22), Check(22));
        mappings["projects"] = JsonNode.Parse("""{"P1/P1.csproj":{"implementationDependencies":["P0/P0.csproj"]}}""");
        SyncPackages();
        string current = Read("graph.generated.json");
        var legacy = Generated;
        legacy["Version"] = 2;
        Write("graph.generated.json", legacy.ToJsonString());
        Assert.Contains("require graph contract version 3", Build("action", success: false, manifest: "graph.generated.json").GetValue<string>());
        Write("graph.generated.json", current);
        Check(22);
        Write("P0/Code.cs", "public class P0 { public static int Value() => 3; public static int Added() => 3; }");
        EqualOutputs(Check(23), Check(23));
        string original = Read("P0/P0.csproj");
        Write("P0/P0.csproj", original.Replace("</Project>", "<PropertyGroup><GenerateDocumentationFile>true</GenerateDocumentationFile><DocumentationFile>bin/$(Configuration)/$(TargetFramework)/P0.xml</DocumentationFile><NoWarn>$(NoWarn);1591</NoWarn></PropertyGroup></Project>"));
        mappings["projects"] = new JsonObject();
        SyncPackages();
        Check(23);
        Check(23);
        Assert.Equal(Bytes("P0/bin/Release/net11.0/P0.xml"), Bytes("P2/bin/Release/net11.0/P0.xml"));
        Write("P0/Code.cs", "public class P0 { public static int Value() => 4; public static int Added() => 3; }");
        EqualOutputs(Check(24), Check(24));
        Write("P0/P0.csproj", Read("P0/P0.csproj").Replace("bin/$(Configuration)/$(TargetFramework)/P0.xml", "bin/$(Configuration)/$(TargetFramework)/custom.xml"));
        Assert.Contains("standard managed outputs", Review(false, "--package-build", "--inputs", PathOf("inputs.json"), "--runfiles", PathOf("packages")));
        Write("P0/P0.csproj", original.Replace("</Project>", """<ItemGroup><Content Include="data.txt" CopyToOutputDirectory="PreserveNewest" /><AdditionalFiles Include="Code.cs" /></ItemGroup></Project>"""));
        Write("P0/Code.cs", "public class P0 { public static int Value() => 3; public static int Added() => 3; }");
        Defaults["properties"] = new JsonObject { ["DisableTransitiveProjectReferences"] = "true" };
        Write("P0/data.txt", "first");
        SyncPackages();
        Check(23);
        Write("P0/data.txt", "second");
        var outputs = Check(23);
        Assert.Equal("second", Read("P2/bin/Release/net11.0/data.txt"));
        EqualOutputs(outputs, Check(23));
        Write("P0/Code.cs", "public class P0 { public static int Value() => 4; public static int Added() => 3; }");
        EqualOutputs(Check(24), Check(24));
        mappings["projects"] = JsonNode.Parse("""{"P1/P1.csproj":{"implementationDependencies":["P2/P2.csproj"]}}""");
        Assert.Contains("direct ProjectReference", Review(false, "--package-build", "--inputs", PathOf("inputs.json"), "--runfiles", PathOf("packages")));
    }

    [Fact]
    public void MultitargetCopyAmbiguityIsRejected()
    {
        foreach (string path in Directory.EnumerateFiles(Root, "*.csproj", SearchOption.AllDirectories)) File.WriteAllText(path, File.ReadAllText(path).Replace("<TargetFramework>net11.0</TargetFramework>", "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>"));
        Assert.Contains("Ambiguous graph dependency copy", Review(false));
        foreach (string path in Directory.EnumerateFiles(Root, "*.csproj", SearchOption.AllDirectories)) File.WriteAllText(path, File.ReadAllText(path).Replace("net11.0;net11.0-windows", "net11.0"));
        Review();
        Check(1);
        Check(1);
        Write("P0/Code.cs", "public class P0 { public static int Value() => 2; }");
        Check(2);
    }

    [Fact]
    public void ToolClosuresCannotOwnApplicationCopies()
    {
        Write("ToolDependency/ToolDependency.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><AssemblyName>P0</AssemblyName></PropertyGroup></Project>""");
        Write("ToolDependency/Code.cs", "public class ToolDependency {}");
        AddGenerator("""<ProjectReference Include="../ToolDependency/ToolDependency.csproj" />""");
        Review();
        foreach (string name in new[] { "P1", "P2" })
        {
            var copies = Generated["Projects"]![$"{name}/{name}.csproj"]!["Configurations"]![0]!["DependencyCopies"]!.AsObject();
            Assert.Equal("P0/bin/Release/net11.0/P0.dll", copies[$"{name}/bin/Release/net11.0/P0.dll"]!.GetValue<string>());
            Assert.DoesNotContain(copies, p => p.Value!.GetValue<string>().StartsWith("Generator/", StringComparison.Ordinal) || p.Value!.GetValue<string>().StartsWith("ToolDependency/", StringComparison.Ordinal));
        }
        Check(11);
        Check(11);
        Write("P0/Code.cs", "public class P0 { public static int Value() => 2; }");
        EqualOutputs(Check(12), Check(12));
        Generator(20);
        EqualOutputs(Check(22), Check(22));
        Write("P1/P1.csproj", Read("P1/P1.csproj").Replace("ReferenceOutputAssembly=\"false\"", "ReferenceOutputAssembly=\"true\""));
        Assert.Contains("Ambiguous graph dependency copy", Review(false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrivateCopiesRemainAbsent(bool recordPath)
    {
        if (recordPath) RenameRoot("-workspace-with-private-copies");
        Write("P2/P2.csproj", Read("P2/P2.csproj").Replace("<OutputType>Exe</OutputType>", ""));
        Write("P2/Code.cs", "public class P2 { public static int Value() => P1.Value(); }");
        Write("Directory.Build.props", Read("Directory.Build.props").Replace("</Project>", "<ItemDefinitionGroup><ProjectReference><Private>false</Private></ProjectReference></ItemDefinitionGroup></Project>"));
        if (recordPath)
        {
            const string target = """<Project><Target Name="RecordExecutionPath" BeforeTargets="CoreCompile"><WriteLinesToFile File="$(IntermediateOutputPath)execution-path.txt" Lines="$(MSBuildProjectFullPath)" Overwrite="true" /></Target></Project>""";
            Write("P0/Directory.Build.targets", target);
            mappings["projects"] = new JsonObject { ["P0/P0.csproj"] = new JsonObject { ["documents"] = Documents("P0/Directory.Build.targets", target, "RecordExecutionPath") } };
        }
        Review();
        void EmptyCopies() => Assert.All(Generated["Projects"]!.AsObject().SelectMany(p => p.Value!["Configurations"]!.AsArray()), c => Assert.Empty(c!["DependencyCopies"]!.AsObject()));
        EmptyCopies();
        Dictionary<string, string> CheckPrivate()
        {
            Clean(true);
            Build("action", manifest: "graph.generated.json");
            foreach (string path in new[] { "P1/bin/Release/net11.0/P0.dll", "P2/bin/Release/net11.0/P0.dll", "P2/bin/Release/net11.0/P1.dll" }) Assert.False(File.Exists(PathOf(path)));
            return Snapshot();
        }
        CheckPrivate();
        CheckPrivate();
        Write("P0/Code.cs", "public class P0 { public static int Value() => 2; }");
        EqualOutputs(CheckPrivate(), CheckPrivate());
        foreach (string path in Directory.EnumerateFiles(Root, "*.csproj", SearchOption.AllDirectories)) File.WriteAllText(path, File.ReadAllText(path).Replace("<TargetFramework>net11.0</TargetFramework>", "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>"));
        Review();
        EmptyCopies();
    }

    [Fact]
    public void ShortViewLifecycle()
    {
        Write("probe/Program.cs", File.ReadAllText(Path.Combine(Repository, "tests/graph_build/ShortDirectory.cs.txt")));
        Write("probe/Probe.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><EnableDefaultCompileItems>false</EnableDefaultCompileItems><UseAppHost>false</UseAppHost></PropertyGroup><ItemGroup><Compile Include=\"Program.cs\" /><Compile Include=\"" + System.Security.SecurityElement.Escape(Path.Combine(Repository, "tools/ShortDirectory.cs")) + "\" /></ItemGroup></Project>");
        Command("build", PathOf("probe/Probe.csproj"), "-c", "Release", "--disable-build-servers", "-p:UseSharedCompilation=false", "-p:NuGetAudit=false");
        Command(PathOf("probe/bin/Release/net11.0/Probe.dll"), PathOf("owned"));
    }
}
