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
            var result = Run(Dotnet, [GraphRunner, "action", Root, PathOf("graph.generated.json"), PathOf("report.json")]);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            Assert.Equal(3, System.Text.Json.Nodes.JsonNode.Parse(Read("report.json"))!["evaluatedProjects"]!.GetValue<int>());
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
