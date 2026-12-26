using System.Text.Json.Nodes;

public sealed class GraphReplay : GraphFixture
{
    [Fact]
    public void FreshBuildPublishAndDependencyCopyIsolation()
    {
        Contract["Properties"]!["DisableTransitiveProjectReferences"] = "true";
        Write("P0/P0.csproj", Read("P0/P0.csproj").Replace("</Project>", """<ItemGroup><EmbeddedResource Include="Resource.txt" /></ItemGroup></Project>"""));
        Write("P0/Resource.txt", "first resource");
        Contract["Projects"]!["P0/P0.csproj"]!["Inputs"]!.AsArray().Add("P0/Resource.txt");
        for (int i = 0; i < 3; i++)
        {
            var project = Contract["Projects"]![$"P{i}/P{i}.csproj"]!;
            project["ReferenceBoundary"] = true;
            var copies = new JsonObject();
            for (int dependency = 0; dependency < i; dependency++)
                foreach (string extension in new[] { "dll", "pdb" })
                    foreach (string prefix in new[] { "", "publish/" })
                        copies[$"P{i}/bin/Release/net11.0/{prefix}P{dependency}.{extension}"] = $"P{dependency}/bin/Release/net11.0/P{dependency}.{extension}";
            project["DependencyCopies"] = copies;
        }
        Dictionary<string, string> Check(int value = 2, string target = "Build")
        {
            Clean();
            Build(target: target);
            Assert.Equal(value.ToString(), Command(PathOf($"P2/bin/Release/net11.0/{(target == "Publish" ? "publish/" : "")}P2.dll")));
            return Snapshot();
        }
        Check(1);
        Check(1);
        var producer = Bytes("P0/bin/Release/net11.0/P0.dll");
        using (var stream = File.OpenWrite(PathOf("P2/bin/Release/net11.0/P0.dll"))) stream.Write("overwrite-linked-destination"u8);
        Assert.Equal(producer, Bytes("P0/bin/Release/net11.0/P0.dll"));
        Write("P0/Code.cs", "public class P0 { public static int Value() => 2; }");
        EqualOutputs(Check(), Check());
        Write("P0/Code.cs", "public class P0 { public static int Value() => 2; public static int Extra() => 3; }");
        Check();
        Write("P0/Resource.txt", "edited resource");
        EqualOutputs(Check(), Check());
        Check(target: "Publish");
        Check(target: "Publish");
    }
}
