public sealed class InitSelection : SyncFixture
{
    private const string App = "App.csproj", Tests = "Tests/Tests.csproj", Library = "A+B/O'Brien&Co.csproj";
    private const string Solution = "sample.slnx";
    private const string Module = "module(name = \"sample\")";

    public InitSelection() => Write("MODULE.bazel", Module);

    private ToolResult Init(params string[] args) => DotnetRun([Runner, "init", Root, SelectedSdk, .. args]);

    [Theory]
    [InlineData(new string[0], new[] { App, Tests }, "app", null, "project_tests")]
    [InlineData(new[] { "--project", App }, new[] { App }, "app", null, null)]
    [InlineData(new[] { "--project", App, "--test", Tests }, new[] { App, Tests }, "app", null, "project_tests")]
    [InlineData(new[] { "--project", Library }, new[] { Library }, null, "app", null)]
    [InlineData(new[] { "--workspace" }, new[] { App, Library, Tests }, "app", "o_brien_co", "project_tests")]
    [InlineData(new[] { "--solution", Solution }, new[] { Solution }, "app", null, null)]
    public void SelectsRootsAndTargets(string[] args, string[] roots, string? app, string? library, string? test)
    {
        Write(Tests, Project);
        Write(Library, Project.Replace("<OutputType>Exe</OutputType>", ""));
        Write(Solution, $"""<Solution><Project Path="{App}" /></Solution>""");
        Write("obj/Ignore.csproj", "broken");
        Init(args).Check();
        Assert.Equal(roots, Graph()["Entries"]!.AsArray().Select(path => path!.GetValue<string>()));

        var build = Read("BUILD.bazel");
        Assert.Contains("name = \"workspace\"", build);
        if (roots is [Solution]) Assert.Contains($"entry = \"{Solution}\"", build);
        else Assert.DoesNotContain("    entry = ", build);
        foreach (var (kind, label, path) in new[] { ("apps", app, App), ("libraries", library, Library), ("tests", test, Tests) })
        {
            if (label is null) Assert.DoesNotContain($"    {kind} = ", build);
            else Assert.Contains($$"""    {{kind}} = {"{{label}}":"{{path}}"}""", build);
        }
    }

    [Fact]
    public void RejectsVstestWithoutDeclaredRunner()
    {
        Write(Tests, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.13.0" />
                <PackageReference Include="xunit.runner.visualstudio" Version="4.0.2" />
              </ItemGroup>
            </Project>
            """);
        Reject("Microsoft.TestPlatform.CLI 18.13.0", "--workspace");
    }

    private void Reject(string error, params string[] args)
    {
        Init(args).Reject(error);
        Assert.Equal(Module, Read("MODULE.bazel"));
        foreach (var file in new[] { "BUILD.bazel", "graph.generated.json", "graph.generated.bzl", "nuget.lock.json" })
            Assert.False(File.Exists(PathOf(file)), $"Rejected Init published {file}");
    }

    [Theory]
    [InlineData("safe relative input", "--project", "../Outside.csproj")]
    [InlineData("safe relative input", "--mappings", "../mappings.json")]
    [InlineData("Specify --mappings once", "--mappings", "a.json", "--mappings", "b.json")]
    [InlineData("Entry properties require a selected graph root", "--mappings", "mappings.json")]
    [InlineData("Use --traversal with a .proj", "--traversal", App)]
    [InlineData("Use --solution with a .sln or .slnx", "--solution", "dirs.proj")]
    [InlineData("Usage:", "--traversal", "dirs.proj", "--solution", Solution)]
    [InlineData("Usage:", "--test", Tests)]
    [InlineData("Each project can be selected only once", "--project", App, "--test", App)]
    public void RejectsInvalidSelections(string error, params string[] args)
    {
        Write("mappings.json", """{"entryProperties":{"Missing.csproj":{"TargetFrameworks":"net11.0"}}}""");
        Reject(error, args);
    }

    [Theory]
    [InlineData("Second", "Select an entry")]
    // Reserve the generated publish label in either project sort order.
    [InlineData("App.Publish", "Conflicting target app_publish for App.csproj", "--workspace")]
    [InlineData("App_publish", "Conflicting target app_publish for App_publish.csproj", "--workspace")]
    [InlineData("Graph.Sources", "Conflicting target graph_sources", "--workspace")]
    [InlineData("Publish.Graph.Sources", "Conflicting target publish_graph_sources", "--workspace")]
    [InlineData("Graph.Partition.Restore", "Conflicting target graph_partition_restore", "--workspace")]
    [InlineData("Graph..Contracts", "Conflicting target graph__contracts", "--workspace")]
    [InlineData("Graph..Pinned", "Conflicting target graph__pinned", "--workspace")]
    public void RejectsAmbiguousTargets(string project, string error, params string[] args)
    {
        Write(project + ".csproj", Project);
        Reject(error, args);
    }
}
