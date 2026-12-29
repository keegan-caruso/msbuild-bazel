public sealed class GraphProfiling : GraphFixture
{
    [Fact]
    public void OptInCountersPreserveOutputs()
    {
        var defaults = new Dictionary<string, string?> { ["RULES_MSBUILD_GRAPH_PROFILE"] = null };
        var report = Build(env: defaults);
        Assert.Null(report["operations"]);
        Assert.DoesNotContain(report.AsObject(), field => field.Key.EndsWith("Seconds", StringComparison.Ordinal)
            || field.Key is "compilerProjects" or "runnerAllocatedBytes" or "processPeakRssBytes");
        Clean();
        Assert.Equal(report.ToJsonString(), Build(env: defaults).ToJsonString());
        Dictionary<string, string> Products() => Snapshot().Where(p => p.Key.Replace('\\', '/').Contains("/bin/Release/net11.0/", StringComparison.Ordinal) && p.Key.EndsWith(".dll", StringComparison.Ordinal)).ToDictionary();
        var expected = Products();
        Clean();
        report = Build(env: new Dictionary<string, string?> { ["RULES_MSBUILD_GRAPH_PROFILE"] = "1" });
        string[] phases = ["evaluationSetup", "projectEvaluation", "configurationSelection", "inputPathValidation", "nodeValidation", "outputOwnershipValidation", "outputOwnershipIndex"];
        Assert.True(report["runnerAllocatedBytes"]!.GetValue<long>() > 0);
        Assert.True(report["compilerProjects"]!.AsObject().Count > 0);
        var operations = report["operations"]!;
        foreach (var phase in phases) Assert.Equal(1, operations[phase]!["calls"]!.GetValue<int>());
        Assert.True(phases.Sum(p => operations[p]!["seconds"]!.GetValue<double>()) <= report["evaluationSeconds"]!.GetValue<double>() + .01);
        Assert.Equal(3, operations["projectLoad"]!["calls"]!.GetValue<int>());
        Assert.Null(operations["projectInstance"]);
        Assert.True(operations["fileHash"]!["bytes"]!.GetValue<long>() > 0);
        Assert.True(new[] { "restoreSeconds", "evaluationSeconds", "inputHashSeconds", "executionSeconds", "verificationSeconds" }.Sum(p => report[p]!.GetValue<double>()) <= report["totalSeconds"]!.GetValue<double>() + .01);
        EqualOutputs(expected, Products());
    }
}
