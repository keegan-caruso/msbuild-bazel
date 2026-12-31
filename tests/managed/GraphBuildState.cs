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
        var graph = ReadJson("graph.generated.json");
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
        graph = ReadJson("graph.generated.json");
        Assert.False(graph["Projects"]!["P2/P2.csproj"]!["Configurations"]![0]!["ReferenceBoundary"]!.GetValue<bool>());
        Check(3);
        Write("P0/data.txt", "second");
        Check(3);
        Assert.Equal("second", Read("P2/bin/Release/net11.0/data.txt"));
    }
}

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

public sealed class GraphReport : GraphFixture
{
    [Fact]
    public void BinaryLogIsOptionalAndDoesNotChangeStructuralReport()
    {
        using var controls = new TemporaryFolder();
        string manifest = controls.At("contract.json");
        Json(manifest, Contract);
        string RunBuild(string label, bool debug = false)
        {
            string report = controls.At(label + ".json");
            string binlog = controls.At(label + ".binlog");
            DotnetRun([GraphRunner, "build", Root, manifest, report, "Build"],
                env: new Dictionary<string, string?> { ["RULES_MSBUILD_GRAPH_BINLOG"] = debug ? "1" : null }).Check();
            if (debug)
                Assert.True(new FileInfo(binlog).Length > 0);
            else
                Assert.False(File.Exists(binlog));
            return File.ReadAllText(report);
        }

        string baseline = RunBuild("baseline");
        var data = JsonNode.Parse(baseline)!.AsObject();
        Assert.Equal(3, data["evaluatedProjects"]!.GetValue<int>());
        Assert.Equal(3, data["compilerTasks"]!.GetValue<int>());
        Assert.NotNull(data["buildNodeEvaluations"]);
        Assert.DoesNotContain(data, field => field.Key.EndsWith("Seconds", StringComparison.Ordinal)
            || field.Key is "operations" or "compilerProjects" or "runnerAllocatedBytes" or "processPeakRssBytes");
        Dictionary<string, string> Products() => Snapshot().Where(file => file.Key.EndsWith(".dll", StringComparison.Ordinal)).ToDictionary();
        var expected = Products();
        Clean();
        Assert.Equal(baseline, RunBuild("repeat"));
        Clean();
        Assert.Equal(baseline, RunBuild("debug", debug: true));
        EqualOutputs(expected, Products());
    }
}

public sealed class GraphResourceState : GraphFixture
{
    [Fact]
    public void ResourcesRegenerateStateAndOwnedCacheOutputs()
    {
        Write("P0/P0.csproj", Read("P0/P0.csproj").Replace("</Project>", """<ItemGroup><EmbeddedResource Include="Resource.resx" /></ItemGroup><PropertyGroup><EnableDefaultEmbeddedResourceItems>false</EnableDefaultEmbeddedResourceItems></PropertyGroup><Target Name="ExplicitCache" AfterTargets="Build"><WriteLinesToFile File="$(OutputPath)custom.GenerateResource.cache" Lines="owned" Overwrite="true" /></Target></Project>"""));
        Write("P0/Code.cs", "public class P0 { public static int Value() => int.Parse(new System.Resources.ResourceManager(\"P0.Resource\", typeof(P0).Assembly).GetString(\"Value\")!); }");
        Write("P0/Resource.resx", """<root><resheader name="resmimetype"><value>text/microsoft-resx</value></resheader><resheader name="version"><value>2.0</value></resheader><data name="Value" xml:space="preserve"><value>1</value></data></root>""");
        var project = Contract["Projects"]!["P0/P0.csproj"]!;
        project["Inputs"]!.AsArray().Add("P0/Resource.resx");
        project["OutputFiles"] = new System.Text.Json.Nodes.JsonArray("P0/bin/Release/net11.0/custom.GenerateResource.cache");
        byte[] Check(int value)
        {
            Clean(true);
            Build("action");
            Execute(value);
            Assert.Equal("owned", Read("P0/bin/Release/net11.0/custom.GenerateResource.cache").Trim());
            Assert.True(File.Exists(PathOf("P0/obj/Release/net11.0/P0.csproj.GenerateResource.cache")));
            return Bytes("P0/bin/Release/net11.0/P0.dll");
        }
        var original = Check(1);
        Assert.Equal(original, Check(1));
        Write("P0/Resource.resx", Read("P0/Resource.resx").Replace("<value>1</value>", "<value>2</value>"));
        Assert.NotEqual(original, Check(2));
        Check(2);
    }
}

public sealed class GraphInitialTargets : GraphFixture
{
    [Fact]
    public void FreshBuildsExecuteInitialTargetsOnce()
    {
        Write("Directory.Build.targets", """<Project InitialTargets="ValidateOnce;SkippedValidation"><Target Name="ValidateOnce"><Error Condition="Exists('$(IntermediateOutputPath)validated.txt')" Text="Initial target repeated after rebuild" /><MakeDir Directories="$(IntermediateOutputPath)" /><WriteLinesToFile File="$(IntermediateOutputPath)validated.txt" Lines="validated" /></Target><Target Name="SkippedValidation" Condition="false"><Error Text="Changed initial condition executed" /></Target></Project>""");
        Contract["SharedInputs"]!.AsArray().Add("Directory.Build.targets");
        void Check(int value, string validation = "validated")
        {
            Clean();
            Build();
            for (int i = 0; i < 3; i++) Assert.Equal(validation, Read($"P{i}/obj/Release/net11.0/validated.txt").Trim());
            Execute(value);
        }
        Check(1);
        Check(1);
        Write("P2/Code.cs", "System.Console.WriteLine(P1.Value() + 1);");
        Check(2);
        Check(2);
        Write("Directory.Build.targets", Read("Directory.Build.targets").Replace("Lines=\"validated\"", "Lines=\"changed\""));
        Check(2, "changed");
        Write("Directory.Build.targets", Read("Directory.Build.targets").Replace("Condition=\"false\"", "Condition=\"true\""));
        Clean();
        Assert.Contains("Changed initial condition executed", Build(success: false).GetValue<string>());
    }
}
