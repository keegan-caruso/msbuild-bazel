using System.Text.Json.Nodes;

public sealed class GraphReport : GraphFixture
{
    [Fact]
    public void BinaryLogIsOptionalAndDoesNotChangeStructuralReport()
    {
        using var controls = new TemporaryFolder();
        string manifest = controls.At("contract.json");
        File.WriteAllText(manifest, Contract.ToJsonString());
        string RunBuild(string label, bool debug = false)
        {
            string report = controls.At(label + ".json");
            string binlog = controls.At(label + ".binlog");
            var result = Run(Dotnet, [GraphRunner, "build", Root, manifest, report, "Build"],
                env: new Dictionary<string, string?> { ["RULES_MSBUILD_GRAPH_BINLOG"] = debug ? "1" : null });
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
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
