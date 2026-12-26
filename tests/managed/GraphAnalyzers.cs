using System.Text.Json.Nodes;

public sealed class GraphAnalyzers : GraphFixture
{
    public GraphAnalyzers() : base(0) { }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DependencyAnalyzersNeverReuseStaleBinOutputs(bool projectReference)
    {
        string references = string.Concat(new[] { "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp" }.Select(name => $"""<Reference Include="{name}" HintPath="$(MSBuildBinPath)/Roslyn/bincore/{name}.dll" Private="false" />"""));
        Write("Generator/Generator.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup>""" + references + """<None Include="$(OutputPath)$(AssemblyName).dll" Pack="true" /></ItemGroup></Project>""");
        void Code(int value) => Write("Generator/Code.cs", "using Microsoft.CodeAnalysis; [Generator] public class Generate : ISourceGenerator { public void Initialize(GeneratorInitializationContext context) {} public void Execute(GeneratorExecutionContext context) { context.AddSource(\"Value.g.cs\", \"public static class Value { public static int Number => " + value + "; }\"); }}");
        Code(1);
        string analyzer = projectReference ? """<ProjectReference Include="../Generator/Generator.csproj" ReferenceOutputAssembly="false" OutputItemType="Analyzer" />""" : """<ProjectReference Include="../Generator/Generator.csproj" ReferenceOutputAssembly="false" /><Analyzer Include="../Generator/bin/Release/net11.0/Generator.dll" />""";
        Write("App/App.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup>""" + analyzer + "</ItemGroup></Project>");
        Write("App/Code.cs", "System.Console.WriteLine(Value.Number);");
        void SyncAnalyzer(params string[] flags) => Command([Runner, Root, SelectedSdk, "App/App.csproj", .. flags]);
        SyncAnalyzer();
        var graph = JsonNode.Parse(Read("graph.generated.json"))!;
        Assert.DoesNotContain(graph["Projects"]!.AsObject().SelectMany(p => p.Value!["Configurations"]!.AsArray()).SelectMany(c => c!["Inputs"]!.AsArray()), p => p!.GetValue<string>().Contains("/bin/", StringComparison.Ordinal));
        void Check(int value)
        {
            Clean(true);
            Build("action", manifest: "graph.generated.json", projects: 2);
            Assert.Equal(value.ToString(), Command(PathOf("App/bin/Release/net11.0/App.dll")));
        }
        Check(1);
        Check(1);
        SyncAnalyzer("--check");
        Code(2);
        Check(2);
        Check(2);
        Write("Generator/external.dll", "undeclared assembly");
        Write("Generator/Generator.csproj", Read("Generator/Generator.csproj").Replace("$(MSBuildBinPath)/Roslyn/bincore/Microsoft.CodeAnalysis.dll", "$(MSBuildProjectDirectory)/external.dll"));
        var failure = Run(Dotnet, [Runner, Root, SelectedSdk, "App/App.csproj"]);
        Assert.NotEqual(0, failure.Code);
        Assert.Contains("SDK/package-owned or label-bound assembly references", failure.Stderr);
    }
}
