using System.Security;

public sealed class GraphEvaluationReuse : GraphFixture
{
    [Fact]
    public void EvaluationContextsRefreshImportsGlobsAndMutations()
    {
        Write("Directory.Build.props", """<Project><Import Project="optional.props" Condition="Exists('optional.props')" /><ItemGroup Condition="false"><Compile Include="$([System.Int32]::Parse('inactive-item-must-not-expand'))" /></ItemGroup></Project>""");
        Write("contract.json", Contract.ToJsonString());
        using var probe = new TemporaryFolder();
        var sources = Directory.EnumerateFiles(Path.Combine(Repository, "tools/GraphBuild"), "*.cs").Where(p => Path.GetFileName(p) != "Program.cs").Append(Path.Combine(Repository, "tools/PreparedPackageStaging.cs"));
        File.WriteAllText(probe.At("Probe.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><Import Project=\"" + SecurityElement.Escape(Path.Combine(Repository, "tools/MSBuildAdapter.props")) + "\" /><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup>" + string.Concat(sources.Select(p => "<Compile Include=\"" + SecurityElement.Escape(p) + "\" />")) + "</ItemGroup></Project>");
        File.WriteAllText(probe.At("Program.cs"), """
            using System.Text.Json;
            using RulesMSBuild;
            using RulesMSBuild.GraphBuild;
            var root = args[0];
            var sdk = args[2];
            Directory.SetCurrentDirectory(root);
            System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) =>
                File.Exists(Path.Combine(sdk, "sdk/11.0.100", name.Name + ".dll")) ? context.LoadFromAssemblyPath(Path.Combine(sdk, "sdk/11.0.100", name.Name + ".dll")) : null;
            var options = new GraphEvaluationOptions(root, sdk);
            MSBuildContext.ConfigureEnvironment(Path.Combine(sdk, "sdk/11.0.100"));
            var contract = JsonSerializer.Deserialize<GraphContract>(File.ReadAllText(args[1]))!;
            using (var first = new GraphInputs(contract, options))
            {
                if (first.Graph.ProjectNodes.Any(node => node.ProjectInstance.GetPropertyValue("OptionalMarker").Length != 0)) throw new Exception("Unexpected initial import");
                foreach (var node in first.Graph.ProjectNodes) node.ProjectInstance.SetProperty("TargetMutation", "must-not-survive");
            }
            File.WriteAllText("optional.props", "<Project><PropertyGroup><OptionalMarker>fresh</OptionalMarker></PropertyGroup></Project>");
            File.WriteAllText("P0/Extra.cs", "public class Extra { }");
            contract = contract with { SharedInputs = [..contract.SharedInputs, "optional.props"] };
            contract.Projects["P0/P0.csproj"] = contract.Projects["P0/P0.csproj"] with { Inputs = [..contract.Projects["P0/P0.csproj"].Inputs, "P0/Extra.cs"] };
            using (var second = new GraphInputs(contract, options))
            {
                if (second.Graph.ProjectNodes.Any(node => node.ProjectInstance.GetPropertyValue("OptionalMarker") != "fresh" || node.ProjectInstance.GetPropertyValue("TargetMutation").Length != 0)) throw new Exception("Stale project or import state");
                var leaf = second.Graph.ProjectNodes.Single(node => node.ProjectInstance.FullPath.EndsWith("P0.csproj"));
                if (!leaf.ProjectInstance.GetItems("Compile").Any(item => item.EvaluatedInclude == "Extra.cs")) throw new Exception("Stale glob");
            }
            File.WriteAllText("optional.props", "<Project><PropertyGroup><OptionalMarker>edited</OptionalMarker></PropertyGroup></Project>");
            using var third = new GraphInputs(contract, options);
            if (third.Graph.ProjectNodes.Any(node => node.ProjectInstance.GetPropertyValue("OptionalMarker") != "edited")) throw new Exception("Stale import bytes");
            File.WriteAllText("Directory.Build.props", File.ReadAllText("Directory.Build.props").Replace("Condition=\"false\"", "Condition=\"true\""));
            bool rejected = false;
            try { using var active = new GraphInputs(contract, options); }
            catch (Exception error) when (error.ToString().Contains("inactive-item-must-not-expand")) { rejected = true; }
            if (!rejected) throw new Exception("Active item expression was skipped");
            Console.WriteLine("PASS: inactive items skipped; active conditions, new imports, globs, import bytes and project mutations refresh");
            """);
        Command("build", probe.At("Probe.csproj"), "-c", "Release");
        Command(probe.At("bin/Release/net11.0/Probe.dll"), Root, PathOf("contract.json"), SDK);
    }
}
