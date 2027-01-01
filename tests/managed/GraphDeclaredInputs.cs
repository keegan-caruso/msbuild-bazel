using System.Text.Json.Nodes;

public sealed class GraphInputDirectories : GraphFixture
{
    public GraphInputDirectories() : base(0) { }

    [Fact]
    public void DirectoryExistenceAndWebDiscoveryRemainDeclared()
    {
        Write("Web.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>""");
        Write("Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.Run();");
        Contract = JsonNode.Parse("""{"Version":4,"Entry":"Web.csproj","SdkVersion":"11.0.101","Properties":{"Configuration":"Release"},"RestorePlan":"ProjectOnly","RestoreLockedMode":[],"ExecutionEngine":"InProcess","SharedInputs":[],"InputDirectories":["wwwroot"],"Projects":{"Web.csproj":{"Inputs":["Web.csproj","Program.cs"],"OutputDirectories":["bin/Release/net11.0","obj/Release/net11.0"]}}}""")!;
        JsonNode Check(string? failure = null)
        {
            RemoveDirectories("bin", "obj");
            var report = Build("action", success: failure is null, projects: 1);
            if (failure is not null) Assert.Contains(failure, report.GetValue<string>());
            return report;
        }
        Check();
        const string discovery = "obj/Release/net11.0/staticwebassets.build.json";
        var baseline = ReadJson(discovery);
        Assert.Contains(baseline["DiscoveryPatterns"]!.AsArray(), p => p!["ContentRoot"]!.GetValue<string>() == PathOf("wwwroot") + "/");
        Directory.Delete(PathOf("wwwroot"));
        Check();
        EqualJson(baseline, ReadJson(discovery));
        Command("msbuild", PathOf("Web.csproj"), "-graphBuild", "-t:Build", "-p:Configuration=Release", "-p:UseSharedCompilation=false");
        EqualJson(baseline, ReadJson(discovery));
        Contract["InputDirectories"]!.AsArray().Add("other-empty");
        Check();
        using var mapping = new TemporaryFolder();
        File.WriteAllText(mapping.At("mapping.json"), """{"projectDefaults":{"inputDirectories":["wwwroot"]}}""");
        Command(Runner, Root, SelectedSdk, "Web.csproj", "--mappings", mapping.At("mapping.json"));
        var generated = ReadJson("graph.generated.json");
        Assert.Equal(4, generated["Version"]!.GetValue<int>());
        Assert.Equal(new[] { "wwwroot" }, generated["InputDirectories"]!.AsArray().Select(p => p!.GetValue<string>()));
        File.Delete(PathOf("graph.generated.json"));
        File.Delete(PathOf("graph.generated.bzl"));
        Contract["InputDirectories"] = new JsonArray("bin/Release/net11.0/empty");
        Check("Input directory overlaps generated state");
        Contract["InputDirectories"] = new JsonArray("Program.cs");
        Check("Expected input directory, found file");
        Contract["InputDirectories"] = new JsonArray("wwwroot");
        Directory.Delete(PathOf("wwwroot"));
        Directory.CreateSymbolicLink(PathOf("wwwroot"), PathOf("other-empty"));
        Check("Symlinks are not supported");
        Directory.Delete(PathOf("wwwroot"));
        Write("Web.csproj", Read("Web.csproj").Replace("</Project>", """<Target Name="DeleteInputDirectory" AfterTargets="Build"><RemoveDir Directories="wwwroot" /></Target></Project>"""));
        Check("Declared input directory is missing");
    }
}

public sealed class GraphSourceGroups : GraphFixture
{
    [Fact]
    public void SourceGroupsPreserveRelativeOriginalItemSpec()
    {
        Write("Directory.Build.props", "<Project><PropertyGroup><DisableTransitiveProjectReferences>true</DisableTransitiveProjectReferences></PropertyGroup></Project>");
        Write("P0/Code.cs", "public class P0 { public static int Value() => 1; } public enum E { First=40 }");
        Write("P2/P2.csproj", Read("P2/P2.csproj").Replace("</Project>", """<ItemGroup><ProjectReference Include="../P0/P0.csproj" ReferenceOutputAssembly="false" Targets="SourceFilesProjectOutputGroup" OutputItemType="ContractSources" /></ItemGroup><Target Name="UseContractSources" BeforeTargets="CoreCompile" DependsOnTargets="ResolveProjectReferences"><ItemGroup><ContractSources IsRooted="$([System.IO.Path]::IsPathRooted('%(ContractSources.OriginalItemSpec)'))"/><Compile Include="@(ContractSources-&gt;WithMetadataValue('Extension','.cs')-&gt;WithMetadataValue('IsRooted','false'))" /></ItemGroup><WriteLinesToFile File="$(IntermediateOutputPath)source-group-observation.txt" Lines="@(ContractSources-&gt;'%(Identity)|%(OriginalItemSpec)|%(IsRooted)')" Overwrite="true"/><WriteLinesToFile File="$(IntermediateOutputPath)source-group-execution-directory.txt" Lines="$(MSBuildProjectDirectory)" Overwrite="true"/></Target></Project>"""));
        Write("P2/Code.cs", "System.Console.WriteLine((int)E.First+P1.Value());");
        Dictionary<string, string> Check(int value)
        {
            Clean();
            Build("action");
            Execute(value);
            var directory = Read("P2/obj/Release/net11.0/source-group-execution-directory.txt").Trim();
            Assert.True(Path.IsPathFullyQualified(directory));
            Assert.Equal("P2", Path.GetFileName(directory));
            string expected = Path.Combine(Path.GetDirectoryName(directory)!, "P0", "Code.cs") + "|Code.cs|False";
            Assert.Contains(expected, Read("P2/obj/Release/net11.0/source-group-observation.txt").Split('\n').Select(s => s.TrimEnd('\r')));
            return Snapshot().Where(p => p.Key.EndsWith(".dll", StringComparison.Ordinal) || p.Key.EndsWith(".pdb", StringComparison.Ordinal)).ToDictionary();
        }
        EqualOutputs(Check(41), Check(41));
        Write("P1/Code.cs", "public class P1 { public static int Value() => 2; }");
        EqualOutputs(Check(42), Check(42));
    }
}
