using System.Text.Json.Nodes;

public sealed class GraphInputDirectories : GraphFixture
{
    public GraphInputDirectories() : base(0) { }

    [Fact]
    public void DirectoryExistenceAndWebDiscoveryRemainDeclared()
    {
        Write("Web.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>""");
        Write("Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.Run();");
        Contract = JsonNode.Parse("""{"Version":4,"Entry":"Web.csproj","SdkVersion":"11.0.100","Properties":{"Configuration":"Release"},"SharedInputs":[],"InputDirectories":["wwwroot"],"Projects":{"Web.csproj":{"Inputs":["Web.csproj","Program.cs"],"OutputDirectories":["bin/Release/net11.0","obj/Release/net11.0"]}}}""")!;
        JsonNode Check(string? failure = null)
        {
            RemoveDirectories("bin", "obj");
            var report = Build("action", success: failure is null, projects: 1);
            if (failure is not null) Assert.Contains(failure, report.GetValue<string>());
            return report;
        }
        Check();
        const string discovery = "obj/Release/net11.0/staticwebassets.build.json";
        var baseline = JsonNode.Parse(Read(discovery))!;
        Assert.Contains(baseline["DiscoveryPatterns"]!.AsArray(), p => p!["ContentRoot"]!.GetValue<string>() == PathOf("wwwroot") + "/");
        Directory.Delete(PathOf("wwwroot"));
        Check();
        Assert.True(JsonNode.DeepEquals(baseline, JsonNode.Parse(Read(discovery))));
        Command("msbuild", PathOf("Web.csproj"), "-graphBuild", "-t:Build", "-p:Configuration=Release", "-p:UseSharedCompilation=false");
        Assert.True(JsonNode.DeepEquals(baseline, JsonNode.Parse(Read(discovery))));
        Contract["InputDirectories"]!.AsArray().Add("other-empty");
        Check();
        using var mapping = new TemporaryFolder();
        File.WriteAllText(mapping.At("mapping.json"), """{"projectDefaults":{"inputDirectories":["wwwroot"]}}""");
        Command(Runner, Root, SelectedSdk, "Web.csproj", "--mappings", mapping.At("mapping.json"));
        var generated = JsonNode.Parse(Read("graph.generated.json"))!;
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
