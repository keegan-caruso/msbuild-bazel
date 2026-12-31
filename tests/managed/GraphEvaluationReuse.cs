using System.Text.Json;
using RulesMSBuild;
using RulesMSBuild.GraphBuild;

// MSBuild reads SDK locations from the process environment during evaluation.
[CollectionDefinition(DisableParallelization = true)]
public sealed class SdkEvaluationCollection;

[Collection<SdkEvaluationCollection>]
public sealed class GraphEvaluationReuse : GraphFixture
{
    [Fact]
    public void EvaluationContextsRefreshImportsGlobsAndMutations()
    {
        Write("Directory.Build.props", """<Project><Import Project="optional.props" Condition="Exists('optional.props')" /><ItemGroup Condition="false"><Compile Include="$([System.Int32]::Parse('inactive-item-must-not-expand'))" /></ItemGroup></Project>""");
        string[] keys = ["DOTNET_HOST_PATH", "MSBUILD_EXE_PATH", "MSBuildSDKsPath"];
        var previous = keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        var cwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = Root;
            MSBuildContext.Bind(SelectedSdk);
            MSBuildContext.ConfigureEnvironment(SelectedSdk);
            CheckEvaluations();
        }
        finally
        {
            Environment.CurrentDirectory = cwd;
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
        }
    }

    private void CheckEvaluations()
    {
        var options = new GraphEvaluationOptions(Root, SDK);
        var contract = Contract.Deserialize<GraphContract>()!;
        using (var first = new GraphInputs(contract, options))
        {
            foreach (var node in first.Graph.ProjectNodes)
            {
                Assert.Empty(node.ProjectInstance.GetPropertyValue("OptionalMarker"));
                node.ProjectInstance.SetProperty("TargetMutation", "must-not-survive");
            }
        }

        void Import(string marker) => Write("optional.props", $"<Project><PropertyGroup><OptionalMarker>{marker}</OptionalMarker></PropertyGroup></Project>");
        Import("fresh");
        Write("P0/Extra.cs", "public class Extra { }");
        contract = contract with { SharedInputs = [.. contract.SharedInputs, "optional.props"] };
        var project = contract.Projects["P0/P0.csproj"];
        contract.Projects["P0/P0.csproj"] = project with { Inputs = [.. project.Inputs, "P0/Extra.cs"] };
        using (var second = new GraphInputs(contract, options))
        {
            Assert.All(second.Graph.ProjectNodes, node =>
            {
                Assert.Equal("fresh", node.ProjectInstance.GetPropertyValue("OptionalMarker"));
                Assert.Empty(node.ProjectInstance.GetPropertyValue("TargetMutation"));
            });
            var leaf = Assert.Single(second.Graph.ProjectNodes, node => node.ProjectInstance.FullPath.EndsWith("P0.csproj"));
            Assert.Contains(leaf.ProjectInstance.GetItems("Compile"), item => item.EvaluatedInclude == "Extra.cs");
        }

        Import("edited");
        using var third = new GraphInputs(contract, options);
        Assert.All(third.Graph.ProjectNodes, node => Assert.Equal("edited", node.ProjectInstance.GetPropertyValue("OptionalMarker")));
        Write("Directory.Build.props", Read("Directory.Build.props").Replace("Condition=\"false\"", "Condition=\"true\""));
        var error = Assert.ThrowsAny<Exception>(() => { using var active = new GraphInputs(contract, options); });
        Assert.Contains("inactive-item-must-not-expand", error.ToString());
    }
}
