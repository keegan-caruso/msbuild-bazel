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
        WithSdk(CheckEvaluations);
    }

    [Fact]
    public void OnlyDeclaredRestoreDiagnosticsAreRequired()
    {
        const string cache = "P0/obj/project.nuget.cache";
        const string spec = "P0/obj/P0.csproj.nuget.dgspec.json";
        var contract = Contract.Deserialize<GraphContract>()! with { Restore = new RestoreContract([], [spec]) };
        var project = contract.Projects["P0/P0.csproj"];
        contract.Projects["P0/P0.csproj"] = project with { Inputs = project.Inputs.Except([cache, spec]).ToArray() };
        var options = new GraphEvaluationOptions(Root, SDK, Restored: true);
        WithSdk(() =>
        {
            Assert.True(File.Exists(PathOf(cache)));
            using (var inputs = new GraphInputs(contract, options))
            {
                var node = inputs.Graph.ProjectNodes.Single(node => inputs.Relative(node) == "P0/P0.csproj");
                Assert.Contains(spec, inputs.For(node).Inputs);
                Assert.DoesNotContain(cache, inputs.For(node).Inputs);
            }
            File.Delete(PathOf(spec));
            var error = Assert.Throws<InvalidDataException>(() => { using var inputs = new GraphInputs(contract, options); });
            Assert.Contains("Missing evaluated graph Restore output: " + spec, error.Message);
        });
    }

    [Theory]
    [InlineData("""{"Source":"template"}""")]
    [InlineData("""{"Rid":"osx-arm64"}""")]
    [InlineData("""{"Rid":"","Source":"template"}""")]
    [InlineData("""{"Rid":"osx-arm64","Source":" "}""")]
    public void TargetTemplateRequiresBothFields(string request) =>
        Assert.Throws<InvalidDataException>(() => TargetAppHost.Parse(request));

    [Fact]
    public void TargetTemplateOnlyBindsDefaultPortableExecutables()
    {
        WithSdk(() =>
        {
            using var inputs = new GraphInputs(Contract.Deserialize<GraphContract>()!, new GraphEvaluationOptions(Root, SDK));
            var executable = inputs.Graph.ProjectNodes.Single(node => node.ProjectInstance.FullPath.EndsWith("P2.csproj")).ProjectInstance;
            var library = inputs.Graph.ProjectNodes.Single(node => node.ProjectInstance.FullPath.EndsWith("P0.csproj")).ProjectInstance;
            var host = new TargetAppHost("osx-arm64", PathOf("template"));
            host.Bind(library);
            Assert.Empty(library.GetPropertyValue("AppHostSourcePath"));

            // A missing template only matters when this project actually needs it.
            foreach (var (name, value) in new[] { ("UseAppHost", "false"), ("RuntimeIdentifier", "linux-arm64"),
                ("AppHostRuntimeIdentifier", "linux-x64"), ("AppHostSourcePath", "custom"), ("TargetFrameworkVersion", "v10.0") })
            {
                var original = executable.GetPropertyValue(name);
                executable.SetProperty(name, value);
                host.Bind(executable);
                Assert.Equal(value, executable.GetPropertyValue(name));
                executable.SetProperty(name, original);
            }
            Assert.Throws<InvalidDataException>(() => host.Bind(executable));
            Write("template", "target template");
            host.Bind(executable);
            Assert.Equal(host.Source, executable.GetPropertyValue("AppHostSourcePath"));
            Assert.Equal(host.Rid, executable.GetPropertyValue("AppHostRuntimeIdentifier"));
            Assert.Empty(executable.GetPropertyValue("RuntimeIdentifier"));
        });
    }

    private void WithSdk(Action run)
    {
        string[] keys = ["DOTNET_HOST_PATH", "MSBUILD_EXE_PATH", "MSBuildSDKsPath"];
        var previous = keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        var cwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = Root;
            MSBuildContext.Bind(SelectedSdk);
            MSBuildContext.ConfigureEnvironment(SelectedSdk);
            run();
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
