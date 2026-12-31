public sealed class SyncInputs : ContractFixture
{
    [Fact]
    public void PackOwnershipFollowsConfiguredTargetRequests()
    {
        Write(App, Project.Replace(Framework, Frameworks));
        Sync();
        var configurations = Configurations();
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
        var inputs = Strings(First()["Inputs"]);
        Assert.DoesNotContain(".graph.nuget.config", inputs);
        Assert.DoesNotContain(".package-source/NuGet.Config", inputs);
        using var scratch = new TemporaryFolder();
        MoveContract(scratch);
        GraphAction(scratch).Check();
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
        Write(source, """
            <Project>
              <Import Project="$(MSBuildThisFileDirectory)bin/Bound.props" />
              <Import Project="$(MSBuildThisFileDirectory)obj/Bound.props" />
            </Project>
            """);
        var directory = Path.GetDirectoryName(source)!;
        Write(Path.Combine(directory, "bin/Bound.props"), "<Project><PropertyGroup><VcMarker>true</VcMarker></PropertyGroup></Project>");
        Write(Path.Combine(directory, "obj/Bound.props"), "<Project><PropertyGroup><ObjMarker>true</ObjMarker></PropertyGroup></Project>");
        var inputs = temp.At("inputs.json");
        var manifest = Bindings(marker, [.. properties.Select(name => ("//:" + name, name))]);
        var project = Project.Replace("</Project>", $$"""
            <Import Project="$({{property}}){{(layoutRoot ? import : "")}}" />
            <Target Name="CheckVc" BeforeTargets="Restore;CoreCompile">
              <Error Condition="'$(VcMarker)' != 'true' or '$(ObjMarker)' != 'true'" Text="Missing declared VC props" />
            </Target>
            </Project>
            """);
        Write(App, project);
        var mapping = Mapping(App, new { documents = Documents(App, project, "CheckVc") });
        var flags = Manifest(temp, manifest, "--package-build");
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
        StageBindings(temp, graph);
        GraphAction(temp).Check();
    }
}
