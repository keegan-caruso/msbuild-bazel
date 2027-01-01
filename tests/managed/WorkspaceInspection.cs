using System.Text.Json.Nodes;

public sealed class WorkspaceInspection : ToolFixture
{
    private const string Library = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
        </Project>
        """;

    private JsonNode Inspect(params string[] args)
    {
        var result = DotnetRun([Runner, "inspect", Root, SelectedSdk, "--output", PathOf("report.json"), .. args]);
        result.Check();
        Assert.Empty(result.Stdout);
        return ReadJson("report.json");
    }

    [Fact]
    public void ReplacesReportWithoutModifyingTheOriginalFile()
    {
        Write("report.json", "original");
        using var stream = new FileStream(PathOf("report.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        Assert.Empty(Inspect()["diagnostics"]!.AsArray());
        Assert.Equal("original", reader.ReadToEnd());
        Assert.Single(Directory.EnumerateFiles(Root));
    }

    [Fact]
    public void InspectsMixedCaseProjectAndWindowsStyleKeyPath()
    {
        Write("App/App.CsProj", Library.Replace("</PropertyGroup>", """
            <AssemblyOriginatorKeyFile>..\Keys\App.snk</AssemblyOriginatorKeyFile>
            </PropertyGroup>
            """));
        Write("Keys/App.snk", "fixture");
        var report = Inspect();
        Assert.Empty(report["diagnostics"]!.AsArray());
        var app = Assert.Single(report["directories"]!["App"]!.AsArray())!;
        Assert.Equal("App/App.CsProj", app["path"]!.GetValue<string>());
        Assert.False(app["requiresFullSync"]!.GetValue<bool>());
        EqualJson("""["Keys/App.snk"]""", app["sharedSources"]);
    }

    [Fact]
    public void ReportsEachMissingReferenceOnceAcrossFrameworks()
    {
        Write("App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net11.0;net10.0</TargetFrameworks></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="Missing.csproj" />
                <ProjectReference Include="Other.csproj" Condition="'$(TargetFramework)' == 'net10.0'" />
              </ItemGroup>
            </Project>
            """);
        var diagnostics = Inspect()["diagnostics"]!.AsArray();
        Assert.Equal(["Missing.csproj", "Other.csproj"], diagnostics.Select(d => d!["message"]!.GetValue<string>()));
    }

    [Fact]
    public void InspectsAllInnerBuildsInDeclaredOrder()
    {
        Write("Lib/Lib.vbproj", Library);
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net11.0; net10.0</TargetFrameworks>
                <OutputType>Exe</OutputType>
              </PropertyGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net11.0'">
                <Compile Include="../Shared/Current.cs" />
                <ProjectReference Include="../Lib/Lib.vbproj" />
              </ItemGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <Compile Include="../Shared/Previous.cs" />
                <PackageReference Include="Example" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        Write("App/Program.cs", "");
        Write("Shared/Previous.cs", "");
        Write("Shared/Current.cs", "");
        var report = Inspect();
        Assert.Empty(report["diagnostics"]!.AsArray());
        var app = Assert.Single(report["directories"]!["App"]!.AsArray())!;
        Assert.Equal("", app["targetFramework"]!.GetValue<string>());
        Assert.Equal("net11.0;net10.0", app["targetFrameworks"]!.GetValue<string>());
        Assert.Equal("Exe", app["outputType"]!.GetValue<string>());
        Assert.True(app["hasPackages"]!.GetValue<bool>());
        Assert.True(app["requiresFullSync"]!.GetValue<bool>());
        Assert.Null(app["outputPath"]);
        EqualJson("""{"net11.0":"App/bin/Release/net11.0","net10.0":"App/bin/Release/net10.0"}""", app["outputPaths"]);
        EqualJson("""["App/App.csproj","App/Program.cs"]""", app["ownedSources"]);
        EqualJson("""["Shared/Current.cs","Shared/Previous.cs"]""", app["sharedSources"]);
        EqualJson("""["Lib/Lib.vbproj"]""", app["projectReferences"]);
    }

    [Fact]
    public void DiagnosesConflictingInnerBuildMetadata()
    {
        Write("Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net11.0;net10.0</TargetFrameworks>
                <AssemblyName Condition="'$(TargetFramework)' == 'net10.0'">Legacy</AssemblyName>
              </PropertyGroup>
            </Project>
            """);
        var diagnostic = Assert.Single(Inspect()["diagnostics"]!.AsArray())!;
        Assert.Contains("must agree across TargetFrameworks", diagnostic["message"]!.GetValue<string>());
    }

    [Fact]
    public void ReportsWhenConditionalItemsRequireFullSync()
    {
        Write("Lib/Lib.csproj", Library);
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup Condition="'$(Configuration)' == 'Release'">
                <ProjectReference Include="../Lib/Lib.csproj" />
              </ItemGroup>
            </Project>
            """);
        var projects = Inspect()["directories"]!;
        Assert.False(projects["Lib"]![0]!["requiresFullSync"]!.GetValue<bool>());
        Assert.True(projects["App"]![0]!["requiresFullSync"]!.GetValue<bool>());
    }

    [Fact]
    public void ReportsEvaluatedInputsAndFailuresWithoutPublishingOrRunningTargets()
    {
        Write("Directory.Build.props", "<Project><PropertyGroup><OutputType>WinExe</OutputType></PropertyGroup></Project>");
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <BaseOutputPath>../out/</BaseOutputPath>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="../Shared/Common.cs" />
                <ProjectReference Include="../Lib/Lib.csproj" />
              </ItemGroup>
              <Target Name="Build"><Error Text="inspection executed a target"/></Target>
            </Project>
            """);
        Write("App/Program.cs", "");
        Write("App/Skip.cs", "");
        Write("App/Extra1.cs", "");
        Write("App/obj/Bad.csproj", "invalid");
        Write("Lib/Lib.csproj", Library);
        Write("Shared/Common.cs", "");
        Write("vendor/Excluded.csproj", "invalid");
        Write("First.csproj", "invalid");
        Write("Second.csproj", "invalid");
        Write("NuGet.Config", "authored");
        Write("App/nuget.config", "nested");
        Write("BUILD.bazel", "# unchanged");
        var before = Directory.GetFiles(Root, "*", SearchOption.AllDirectories).ToDictionary(file => file, Digest);
        DotnetRun([Runner, "inspect", Root, SelectedSdk, "--output", PathOf("report.json"), "--exclude", "../*.cs"])
            .Reject("Expected a safe relative input path");
        var report = Inspect("--exclude", "vendor", "--exclude", "App/Skip*.cs", "--exclude", "App/Extra?.cs");
        var app = Assert.Single(report["directories"]!["App"]!.AsArray())!;
        Assert.Equal("WinExe", app["outputType"]!.GetValue<string>());
        Assert.Equal("out/Release/net11.0", app["outputPath"]!.GetValue<string>());
        EqualJson("""["App/App.csproj","App/Program.cs"]""", app["ownedSources"]);
        EqualJson("""["Directory.Build.props","Shared/Common.cs"]""", app["sharedSources"]);
        EqualJson("""["Lib/Lib.csproj"]""", app["projectReferences"]);
        Assert.Equal(["First.csproj", "Second.csproj"], report["diagnostics"]!.AsArray().Select(d => d!["path"]!.GetValue<string>()));
        Assert.All(report["diagnostics"]!.AsArray(), d => Assert.NotEmpty(d!["code"]!.GetValue<string>()));
        Assert.Equal(before, Directory.GetFiles(Root, "*", SearchOption.AllDirectories)
            .Where(file => file != PathOf("report.json")).ToDictionary(file => file, Digest));
    }

    [Fact]
    public void ResolvesImportsAndProjectReferencesFromTheAuthoredFile()
    {
        Write("App/App.csproj", Library.Replace("</Project>", """<Import Project="../Build/Shared.props" /></Project>"""));
        Write("Build/Shared.props", """
            <Project>
              <Import Project="$(MSBuildThisFileDirectory)$(MSBuildThisFileName).targets" />
              <ItemGroup>
                <ProjectReference Include="$(MSBuildThisFileDirectory)../Lib/Lib.csproj" />
              </ItemGroup>
            </Project>
            """);
        Write("Build/Shared.targets", """
            <Project>
              <PropertyGroup Condition="Exists('$(MSBuildThisFileFullPath).tag')"><AssemblyName>FromTarget</AssemblyName></PropertyGroup>
            </Project>
            """);
        Write("Build/Shared.targets.tag", "");
        Write("Lib/Lib.csproj", Library);
        var report = Inspect();
        Assert.Empty(report["diagnostics"]!.AsArray());
        var app = Assert.Single(report["directories"]!["App"]!.AsArray())!;
        Assert.False(app["requiresWholeGraph"]!.GetValue<bool>());
        Assert.Equal("FromTarget", app["assemblyName"]!.GetValue<string>());
        EqualJson("""["Build/Shared.props","Build/Shared.targets","Build/Shared.targets.tag"]""", app["sharedSources"]);
        EqualJson("""["Lib/Lib.csproj"]""", app["projectReferences"]);
    }

    [Fact]
    public void InspectedProbeSourcesReproduceTheGroupContract()
    {
        Write("Custom.props", """
            <Project>
              <PropertyGroup Condition="Exists('$(MSBuildThisFileDirectory)$(MSBuildThisFileName).CS')">
                <AssemblyName>ProbeMatched</AssemblyName>
              </PropertyGroup>
            </Project>
            """);
        Write("Custom.CS", "shared");
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$([MSBuild]::GetPathOfFileAbove('Custom.props'))" />
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputPath Condition="Exists('feature.tag')">../custom/</OutputPath>
              </PropertyGroup>
              <ItemGroup><None Remove="feature.tag" /></ItemGroup>
            </Project>
            """);
        Write("App/feature.tag", "local");
        Write("App/Code.cs", "public class Code {}");
        var report = Inspect();
        Assert.Empty(report["diagnostics"]!.AsArray());
        var app = Assert.Single(report["directories"]!["App"]!.AsArray())!;
        EqualJson("""["App/App.csproj","App/Code.cs","App/feature.tag"]""", app["ownedSources"]);
        EqualJson("""["Custom.CS","Custom.props"]""", app["sharedSources"]);
        Assert.Equal("ProbeMatched", app["assemblyName"]!.GetValue<string>());
        Assert.Equal("custom/net11.0", app["outputPath"]!.GetValue<string>());

        var sources = app["ownedSources"]!.AsArray().Concat(app["sharedSources"]!.AsArray())
            .Select(file => file!.GetValue<string>()).ToArray();
        Write("paths.params", string.Join('\n', sources) + "\n");
        Write("inputs.json", """{"Inputs":[],"Packages":[]}""");
        Write("groups.json", $$$$"""
            {"root":"//:app","groups":{"//:app":{
              "projects":{"App/App.csproj":{"frameworks":["net11.0"],"assembly":"ProbeMatched.dll","kind":"Library","output":"custom/net11.0"}},
              "sources":{{{{Serialize(sources)}}}},"deps":[]}}}
            """);
        DotnetRun([Runner, "prepare", PathOf("paths.params"), PathOf("out"), SelectedSdk, "--inputs", PathOf("inputs.json"),
            "App/App.csproj", "--configuration", "Release", "--group-plan", PathOf("groups.json"), "--contract-only"], Root).Check();
        var digests = ReadJson("out/graph.generated.json")["DefinitionDigests"]!;
        foreach (var marker in new[] { "Custom.CS", "App/feature.tag" })
            Assert.Equal(FileHash(marker), digests[marker]!.GetValue<string>());

        var excluded = Inspect("--exclude", "Custom.CS");
        var diagnostic = Assert.Single(excluded["diagnostics"]!.AsArray())!;
        Assert.Equal("unsupported-probe", diagnostic["code"]!.GetValue<string>());
        Assert.Contains("Custom.CS", diagnostic["message"]!.GetValue<string>());
        var filtered = Assert.Single(excluded["directories"]!["App"]!.AsArray())!;
        EqualJson("""["Custom.props"]""", filtered["sharedSources"]);
        Assert.Equal("App", filtered["assemblyName"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Exists('missing.tag')")]
    [InlineData("Exists('*.tag')")]
    [InlineData("Exists('Code.cs')")]
    [InlineData("Exists('../Lib/Lib.csproj')")]
    [InlineData("Exists('../Lib/Lib.vbproj')")]
    [InlineData("Exists('../Lib/Lib.fsproj')")]
    [InlineData("$([System.IO.File]::Exists('Code.cs'))")]
    public void DiagnosesUnsupportedProbesWithoutLosingProjects(string condition)
    {
        Write("App/App.csproj", Library.Replace("</PropertyGroup>", $"""<Marked Condition="{condition}">1</Marked></PropertyGroup>"""));
        Write("App/Code.cs", "");
        Write("Lib/Lib.csproj", Library);
        Write("Lib/Lib.fsproj", Library);
        Write("Lib/Lib.vbproj", Library);
        var report = Inspect();
        var diagnostic = Assert.Single(report["diagnostics"]!.AsArray())!;
        Assert.Equal("unsupported-probe", diagnostic["code"]!.GetValue<string>());
        Assert.Equal("App/App.csproj", diagnostic["path"]!.GetValue<string>());
        Assert.Equal(2, report["directories"]!.AsObject().Count);
        EqualJson("""["Lib/Lib.csproj"]""", report["directories"]!["Lib"]![0]!["ownedSources"]);
    }

    [Fact]
    public void InspectsConditionsAlongsideOrdinaryPropertyFunctions()
    {
        Write("App/App.csproj", Library.Replace("</PropertyGroup>", """
            <AssemblyName Condition="Exists('../version.tag')">$([System.String]::Copy('FromProps'))</AssemblyName>
            </PropertyGroup>
            """));
        Write("version.tag", "");
        var report = Inspect();
        Assert.Empty(report["diagnostics"]!.AsArray());
        var app = Assert.Single(report["directories"]!["App"]!.AsArray())!;
        Assert.Equal("FromProps", app["assemblyName"]!.GetValue<string>());
        Assert.True(app["requiresWholeGraph"]!.GetValue<bool>());
        EqualJson("""["version.tag"]""", app["sharedSources"]);
    }

    [Fact]
    public void ReportsNativeAotAsAFullWorkspaceBuild()
    {
        Write("App/App.csproj", Library.Replace("</PropertyGroup>", "<PublishAot>true</PublishAot></PropertyGroup>"));
        var app = Inspect()["directories"]!["App"]![0]!;
        Assert.True(app["requiresWholeGraph"]!.GetValue<bool>());
        Assert.True(app["requiresFullSync"]!.GetValue<bool>());
    }

    [Fact]
    public void ClassifiesOverlappingRootSourcesAndSkipsTemporaryResolverFiles()
    {
        Write("Tests.csproj", Library.Replace("<PropertyGroup>", "<PropertyGroup><OutputType>Exe</OutputType>"));
        Write("Other.csproj", Library);
        Write("Common.cs", "");
        var report = Inspect();
        var projects = report["directories"]![""]!.AsArray();
        Assert.Equal(2, projects.Count);
        EqualJson("""["Other.csproj"]""", projects[0]!["ownedSources"]);
        EqualJson("""["Tests.csproj"]""", projects[1]!["ownedSources"]);
        Assert.All(projects, project => EqualJson("""["Common.cs"]""", project!["sharedSources"]));
        Assert.Equal("executable", projects[1]!["testProtocol"]!.GetValue<string>());
        EqualJson(report, Inspect());
    }

    [Fact]
    public void AllowsExternalAdapterLockButRequiresCollectorIdentity()
    {
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.0.0" />
                <PackageReference Include="Microsoft.TestPlatform.CLI" Version="18.13.0" />
                <PackageReference Include="xunit.runner.visualstudio" Version="4.0.2" />
              </ItemGroup>
            </Project>
            """;
        Write("Tests.csproj", project);
        var report = Inspect();
        Assert.Empty(report["diagnostics"]!.AsArray());
        var tests = Assert.Single(report["directories"]![""]!.AsArray())!;
        Assert.Equal("vstest", tests["testProtocol"]!.GetValue<string>());
        Assert.True(tests["hasPackages"]!.GetValue<bool>());
        Assert.Empty(tests["testAdapters"]!.AsArray());
        EqualJson("""{"@nuget//:microsoft.testplatform.cli__18.13.0":"contentFiles/any/net10.0/vstest.console.dll"}""", tests["testRunner"]);

        Write("Tests.csproj", project.Replace("</ItemGroup>", """<PackageReference Include="coverlet.collector" Version="10.1.1" /></ItemGroup>"""));
        var diagnostic = Assert.Single(Inspect()["diagnostics"]!.AsArray())!;
        Assert.Equal("unlocked-adapter", diagnostic["code"]!.GetValue<string>());
        Assert.Contains("coverlet.collector/10.1.1", diagnostic["message"]!.GetValue<string>());

        Write("Tests.csproj", project);
        Write("nuget.lock.json", """{"version":2,"packages":[{"id":"xunit.runner.visualstudio","version":"4.0.2"}]}""");
        Assert.Equal("unlocked-runner", Assert.Single(Inspect()["diagnostics"]!.AsArray())!["code"]!.GetValue<string>());
    }

    [Fact]
    public void UsesLockedAdapterIdentitiesAndCentralVersions()
    {
        Write("Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Microsoft.TestPlatform.CLI" Version="18.13.0" />
                <PackageVersion Include="Xunit.Runner.VisualStudio" Version="4.0.2" />
                <PackageVersion Include="coverlet.collector" Version="10.1.1" />
              </ItemGroup>
            </Project>
            """);
        Write("Tests/Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" />
                <PackageReference Include="Microsoft.TestPlatform.CLI" />
                <PackageReference Include="xunit.runner.visualstudio" />
                <PackageReference Include="coverlet.collector" />
                <PackageReference Include="NUnit3TestAdapter" VersionOverride="6.4.0" />
              </ItemGroup>
            </Project>
            """);
        Write("nuget.lock.json", """
            {"version":2,"packages":[
              {"id":"Microsoft.TestPlatform.CLI","version":"18.13.0"},
              {"id":"Xunit.Runner.VisualStudio","version":"4.0.2"},
              {"id":"xunit.runner.visualstudio","version":"3.0.0"},
              {"id":"NUnit3TestAdapter","version":"5.0.0"},
              {"id":"Coverlet.Collector","version":"10.1.1"}
            ]}
            """);
        var report = Inspect();
        var tests = Assert.Single(report["directories"]!["Tests"]!.AsArray())!;
        Assert.Equal("vstest", tests["testProtocol"]!.GetValue<string>());
        EqualJson("""["@nuget//:xunit.runner.visualstudio__4.0.2"]""", tests["testAdapters"]);
        Assert.Equal("coverlet", tests["testCoverage"]!.GetValue<string>());
        Assert.Equal("@nuget//:coverlet.collector__10.1.1", tests["testCoverageCollector"]!.GetValue<string>());
        Assert.Equal("unlocked-adapter", Assert.Single(report["diagnostics"]!.AsArray())!["code"]!.GetValue<string>());
    }

    [Fact]
    public void ProjectsTraversalWithLockedLocalSdkAndEvaluatedReferences()
    {
        using var scratch = new TemporaryFolder();
        var archive = scratch.At("microsoft.build.traversal.4.1.82.nupkg");
        WritePackage(archive,
            ("Microsoft.Build.Traversal.nuspec", """
                <package><metadata><id>Microsoft.Build.Traversal</id><version>4.1.82</version>
                <authors>tests</authors><description>fixture</description></metadata></package>
                """),
            ("Sdk/Sdk.props", """
                <Project><PropertyGroup><UsingMicrosoftTraversalSdk>true</UsingMicrosoftTraversalSdk>
                <Selected>src</Selected></PropertyGroup></Project>
                """),
            ("Sdk/Sdk.targets", "<Project/>"));
        Write("global.json", """{"msbuild-sdks":{"Microsoft.Build.Traversal":"4.1.82"}}""");
        Write("dirs.proj", """
            <Project Sdk="Microsoft.Build.Traversal">
              <ItemGroup>
                <ProjectReference Include="$(Selected)/**/*.csproj" Exclude="src/Skip/**/*.csproj"
                                  Condition="'$(Configuration)'=='Release' And Exists('src/Keep/A.csproj')" />
                <ProjectReference Include="Missing.csproj" Condition="'$(Configuration)'!='Release'" />
              </ItemGroup>
            </Project>
            """);
        Write("src/Keep/A.csproj", Library);
        Write("src/Keep/B.csproj", Library);
        Write("src/Skip/C.csproj", Library);
        Write("src/Vendor/D.csproj", "invalid");
        var report = Inspect("--sdk-archive", archive, "--exclude", "src/Vendor");
        Assert.Empty(report["diagnostics"]!.AsArray());
        var traversal = Assert.Single(report["directories"]![""]!.AsArray())!;
        Assert.True(traversal["isTraversal"]!.GetValue<bool>());
        EqualJson("""["src/Keep/A.csproj","src/Keep/B.csproj"]""", traversal["projectReferences"]);
        Assert.Equal(2, report["directories"]!["src/Keep"]!.AsArray().Count);
        Assert.Null(report["directories"]!["src/Vendor"]);
        Assert.False(Directory.Exists(PathOf(".nuget")));
        Assert.False(File.Exists(PathOf("NuGet.Config")));
    }
}
