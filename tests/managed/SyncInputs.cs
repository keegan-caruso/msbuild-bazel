using System.Text.Json;
using RulesMSBuild;

public sealed class SyncInputs : InputFixture
{
    [Fact]
    public void PackOwnershipFollowsConfiguredTargetRequests()
    {
        Write(App, Project.Replace("<TargetFramework>net11.0</TargetFramework>",
            "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>"));
        Sync();
        var configurations = Graph()["Projects"]![App]!["Configurations"]!.AsArray();
        var owner = Assert.Single(configurations, c => c!.AsObject().ContainsKey("PackOutputFiles"))!;
        Assert.Equal("", (string?)owner["Properties"]!["TargetFramework"]);
        Assert.Equal(["bin/Release/App.1.0.0.nupkg"], Strings(owner["PackOutputFiles"]));

        Write(App, Project.Replace("</PropertyGroup>", "<IsPackable>false</IsPackable></PropertyGroup>"));
        Sync();
        Assert.DoesNotContain("PackOutputFiles", Read(Contract));
    }

    [Fact]
    public void PackPathsCannotEscapeWorkspace()
    {
        Write(App, Project.Replace("</PropertyGroup>", "<PackageOutputPath>../outside/</PackageOutputPath></PropertyGroup>"));
        Assert.Contains("safe relative input path", Sync(success: false));
        Assert.False(Path.Exists(PathOf(Contract)));
    }

    [Fact]
    public void RootProjectExcludesPrivateRestoreConfiguration()
    {
        Sync(flags: ["--package-build"]);
        var inputs = Strings(Configuration(Graph())["Inputs"]);
        Assert.DoesNotContain(".graph.nuget.config", inputs);
        Assert.DoesNotContain(".package-source/NuGet.Config", inputs);
        using var scratch = new TemporaryFolder();
        File.Move(PathOf(Contract), scratch.At(Contract));
        File.Delete(PathOf(Declaration));
        var result = Run(Dotnet, [GraphRunner, "action", Root, scratch.At(Contract), scratch.At("report.json")]);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
    }

    [Theory]
    [InlineData("PbtDir", "PresentationBuildTasks.dll", true)]
    [InlineData("VCTargetsPath", "Microsoft.Cpp.Default.props", true)]
    [InlineData("WindowsSdkDir", "DesignTime/CommonConfiguration/Neutral/ucrt.props", true)]
    [InlineData("Windows10SdkPath", "DesignTime/CommonConfiguration/Neutral/ucrt.props", true, "WindowsSdkDir")]
    [InlineData("UniversalCRTSdkDir", "DesignTime/CommonConfiguration/Neutral/ucrt.props", true)]
    [InlineData("CustomTargetsFile", "Custom.targets", false)]
    public void NativeBindingsUseDeclaredLayoutRoots(string property, string import, bool layoutRoot, string? alias = null)
    {
        using var temp = new TemporaryFolder();
        var marker = "nested/" + import;
        var properties = alias is null ? new[] { property } : new[] { property, alias };
        var source = temp.At("tool/" + marker);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, """
            <Project>
              <Import Project="$(MSBuildThisFileDirectory)bin/Bound.props" />
              <Import Project="$(MSBuildThisFileDirectory)obj/Bound.props" />
            </Project>
            """);
        var directory = Path.GetDirectoryName(source)!;
        Directory.CreateDirectory(Path.Combine(directory, "bin"));
        Directory.CreateDirectory(Path.Combine(directory, "obj"));
        File.WriteAllText(Path.Combine(directory, "bin/Bound.props"), "<Project><PropertyGroup><VcMarker>true</VcMarker></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(directory, "obj/Bound.props"), "<Project><PropertyGroup><ObjMarker>true</ObjMarker></PropertyGroup></Project>");
        var inputs = temp.At("inputs.json");
        File.WriteAllText(inputs, JsonSerializer.Serialize(new
        {
            inputs = Array.Empty<object>(),
            packages = Array.Empty<object>(),
            bindings = properties.Select(name => new { label = "//:" + name, property = name, runfiles = new[] { "tool" }, entry = marker, closure = true })
        }));
        var project = Project.Replace("</Project>", $$"""
            <Import Project="$({{property}}){{(layoutRoot ? import : "")}}" />
            <Target Name="CheckVc" BeforeTargets="Restore;CoreCompile">
              <Error Condition="'$(VcMarker)' != 'true' or '$(ObjMarker)' != 'true'" Text="Missing declared VC props" />
            </Target>
            </Project>
            """);
        Write(App, project);
        var mapping = Mapping(App, new { documents = Documents(App, project, "CheckVc") });
        string[] flags = ["--inputs", inputs, "--runfiles", temp.Root, "--package-build"];
        var manifest = File.ReadAllText(inputs);
        if (layoutRoot)
        {
            File.Copy(source, temp.At("tool/nested/Other.props"));
            File.WriteAllText(inputs, manifest.Replace(import, "Other.props"));
            Assert.Contains(property + " requires a declared " + import, Sync(mapping, flags, success: false));
            File.WriteAllText(inputs, manifest);
        }
        Sync(mapping, flags);
        var graph = Graph();
        foreach (var (index, name) in properties.Index())
            Assert.Equal($".graph-tools/{index}/" + marker, (string?)graph["ToolProperties"]![name]);
        Assert.DoesNotContain(temp.Root, Read(Contract));
        Sync(mapping, [.. flags, "--check"]);
        File.Move(PathOf(Contract), temp.At(Contract));
        File.Delete(PathOf(Declaration));
        foreach (var (index, _) in properties.Index())
            foreach (var file in Directory.EnumerateFiles(temp.At("tool"), "*", SearchOption.AllDirectories))
                Write($".graph-tools/{index}/" + Path.GetRelativePath(temp.At("tool"), file), File.ReadAllText(file));
        Write(".graph-tools/bindings.json", graph["ToolProperties"]!.ToJsonString());
        var result = Run(Dotnet, [GraphRunner, "action", Root, temp.At(Contract), temp.At("report.json")]);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
    }
}
