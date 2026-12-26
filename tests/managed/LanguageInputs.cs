using RulesMSBuild;

public sealed class LanguageInputs : InputFixture
{
    private void FSharpProject()
    {
        Write(Library, """
            <Project Sdk="Microsoft.NET.Sdk">
            <PropertyGroup><TargetFramework>net11.0</TargetFramework><DisableImplicitFSharpCoreReference>true</DisableImplicitFSharpCoreReference></PropertyGroup>
            <ItemGroup><Compile Include="Library.fsi" /><Compile Include="Library.fs" /></ItemGroup></Project>
            """);
        Write("Library.fsi", "module Library\nval answer: int\n");
        Write("Library.fs", "module Library\nlet answer = 42\n");
        Write(App, Project.Replace("</Project>", """<ItemGroup><ProjectReference Include="Library.fsproj" /></ItemGroup></Project>"""));
    }

    [Fact]
    public void FSharpExplicitInputsAndConservativeDependencyBoundaries()
    {
        FSharpProject();
        var mapping = Mapping(Library, new { });
        Sync(mapping);
        var graph = Graph();
        var library = Configuration(graph, Library);
        Assert.Contains("Library.fsi", Strings(library["Inputs"]));
        Assert.Contains("Library.fs", Strings(library["Inputs"]));
        Assert.False((bool)library["ReferenceBoundary"]!);
        Assert.False((bool)Configuration(graph)["ReferenceBoundary"]!);
        Sync(mapping, ["--check"]);
        foreach (string project in new[] { Library, App })
            Assert.Contains(BoundaryError, Sync(Mapping(project, new { referenceBoundary = true }), success: false));
    }

    [Fact]
    public void FSharpDefaultReferenceResolutionRetainsConservativeGraph()
    {
        FSharpProject();
        Sync(flags: Resolve);
        var graph = Graph();
        foreach (string project in new[] { App, Library })
        {
            var config = Configuration(graph, project);
            Assert.False((bool)config["ReferenceBoundary"]!);
            Assert.False((bool?)config["CompilerReferencesComplete"] ?? false);
        }
        Sync(flags: [.. Resolve, "--check"]);
        Assert.Contains(BoundaryError, Sync(Mapping(Library, new { referenceBoundary = true }), Resolve, success: false));
    }

    [Fact]
    public void FSharpDependencyBoundariesFollowConsumersOnly()
    {
        FSharpProject();
        string bridge = Project.Replace("<OutputType>Exe</OutputType>", "");
        Write("Bridge.csproj", bridge.Replace("</Project>", """<ItemGroup><ProjectReference Include="Library.fsproj" /></ItemGroup></Project>"""));
        Write("Independent.csproj", bridge);
        Write(App, Project.Replace("</Project>",
            """<ItemGroup><ProjectReference Include="Bridge.csproj" /><ProjectReference Include="Independent.csproj" /></ItemGroup></Project>"""));
        Sync();
        var graph = Graph();
        foreach (string project in new[] { App, "Bridge.csproj", Library })
            Assert.False((bool)Configuration(graph, project)["ReferenceBoundary"]!);
        Assert.True((bool)Configuration(graph, "Independent.csproj")["ReferenceBoundary"]!);
    }

    [Fact]
    public void FSharpCompileGlobsRequireExplicitOrderedSources()
    {
        FSharpProject();
        Assert.Contains("Compile globs require a C# project",
            Sync(Mapping(Library, new { compileGlobs = new[] { "src/*.cs" } }), success: false));
    }
}
