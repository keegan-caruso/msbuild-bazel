using System.Text.Json.Nodes;

public sealed class GraphInvalidation : GraphFixture
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImplementationCopiesAndCompilerVisibility(bool transitive)
    {
        Write("Directory.Build.props", $"""<Project><PropertyGroup><DisableTransitiveProjectReferences>{(!transitive).ToString().ToLowerInvariant()}</DisableTransitiveProjectReferences><GenerateDocumentationFile>true</GenerateDocumentationFile></PropertyGroup></Project>""");
        Sync();
        var graph = JsonNode.Parse(Read("graph.generated.json"))!;
        Assert.All(graph["Projects"]!.AsObject(), p => Assert.True(p.Value!["Configurations"]![0]!["ReferenceBoundary"]!.GetValue<bool>()));
        Dictionary<string, string> Check(int expected = 2, string target = "Build")
        {
            Clean();
            Build("action", target: target, manifest: "graph.generated.json");
            Assert.Equal(expected.ToString(), Command(PathOf($"P2/bin/Release/net11.0/{(target == "Publish" ? "publish/" : "")}P2.dll")));
            return Snapshot();
        }
        Check(1);
        Write("P0/Code.cs", "/// <summary>Changed documentation</summary>\npublic class P0 { public static int Value() => 2; }");
        EqualOutputs(Check(), Check());
        Assert.Contains("Changed documentation", Read("P2/bin/Release/net11.0/P0.xml"));
        Write("P0/Code.cs", "public class P0 { public static int Value() => 2; public static int Extra() => 3; }");
        EqualOutputs(Check(), Check());
        Write("P1/Code.cs", "public class P1 { public static int Value() => P0.Value(); public static int Extra() => 4; }");
        Check();
        Check(target: "Publish");
        Write("P0/Code.cs", "public class P0 { public static int Value() => 3; public static int Extra() => 3; }");
        EqualOutputs(Check(3, "Publish"), Check(3, "Publish"));
        string original = Read("P0/P0.csproj");
        Write("P0/P0.csproj", original.Replace("</Project>", "<PropertyGroup><GenerateDocumentationFile>false</GenerateDocumentationFile></PropertyGroup></Project>"));
        Assert.Contains("Graph definition changed", Build("inspect", success: false, manifest: "graph.generated.json").GetValue<string>());
        Sync();
        Check(3);
        Assert.False(File.Exists(PathOf("P2/bin/Release/net11.0/P0.xml")));
        Write("P0/P0.csproj", original);
        Sync();
        Check(3);
        Assert.True(File.Exists(PathOf("P2/bin/Release/net11.0/P0.xml")));
        Write("P0/P0.csproj", original.Replace("</Project>", """<ItemGroup><None Update="data.txt" CopyToOutputDirectory="PreserveNewest" /></ItemGroup></Project>"""));
        Write("P0/data.txt", "first");
        Sync();
        graph = JsonNode.Parse(Read("graph.generated.json"))!;
        Assert.False(graph["Projects"]!["P2/P2.csproj"]!["Configurations"]![0]!["ReferenceBoundary"]!.GetValue<bool>());
        Check(3);
        Write("P0/data.txt", "second");
        Check(3);
        Assert.Equal("second", Read("P2/bin/Release/net11.0/data.txt"));
    }
}
