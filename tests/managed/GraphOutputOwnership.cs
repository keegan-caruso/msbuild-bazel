public sealed partial class GraphOutputOwnership : GraphFixture
{
    public GraphOutputOwnership() : base(4) { }

    [Fact]
    public void DiamondSeedBodyAndApiMatchRawCompilerOutputs()
    {
        Write("P2/P2.csproj", Read("P2/P2.csproj").Replace("../P1/P1.csproj", "../P0/P0.csproj"));
        Write("P2/Code.cs", Read("P2/Code.cs").Replace("P1.Value()", "P0.Value()"));
        Write("P3/P3.csproj", Read("P3/P3.csproj").Replace("</Project>", """<ItemGroup><ProjectReference Include="../P1/P1.csproj" /></ItemGroup></Project>"""));
        Write("Directory.Build.props", Read("Directory.Build.props").Replace("</PropertyGroup>", "<DisableTransitiveProjectReferences>true</DisableTransitiveProjectReferences></PropertyGroup>"));
        Command(Runner, Root, SelectedSdk, "P3/P3.csproj");
        Dictionary<string, string> Products() => Snapshot().Where(p => p.Key.Replace('\\', '/').Contains("/bin/Release/net11.0/", StringComparison.Ordinal) && (p.Key.EndsWith(".dll", StringComparison.Ordinal) || p.Key.EndsWith(".pdb", StringComparison.Ordinal))).ToDictionary();
        foreach (string code in new[] { "=> 1;", "=> 2;", "=> 2; public static int Added() => 3;" })
        {
            Write("P0/Code.cs", "public class P0 { public static int Value() " + code + " }");
            Clean();
            Build("action", manifest: "graph.generated.json", projects: 4);
            var built = Products();
            Clean();
            Command("msbuild", PathOf("P3/P3.csproj"), "-graphBuild", "-m:4", "-t:Build", "-p:Configuration=Release", "-p:UseSharedCompilation=false", "-p:DisableTransitiveProjectReferences=true", "-p:NETCoreSdkBundledVersionsProps=" + Path.Combine(SelectedSdk, "Microsoft.NETCoreSdk.BundledVersions.props"), "-p:PathMap=" + Root + "=/_/workspace%2C" + SDK + "=/_/sdk");
            EqualOutputs(built, Products());
        }
    }
}
