using System.Text.Json.Nodes;

public sealed class NuGetUpdate : NuGetFixture
{
    [Fact]
    public void NativeProjectWithoutRestoreMetadataPreservesManagedLocks()
    {
        Write("NuGet.Config", EmptySources);
        const string app = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """;
        Write("App.csproj", app);
        var args = Update(Root, "App.csproj");
        ExpectSuccess(args);
        var manifest = Read("nuget.lock.json");
        var managedLock = Read("packages.lock.json");

        Write("App.csproj", app.Replace("</Project>", """
              <ItemGroup><ProjectReference Include="bridge/Bridge.vcxproj" /></ItemGroup>
            </Project>
            """));
        Write("bridge/Bridge.vcxproj", """
            <Project>
              <PropertyGroup>
                <CLRSupport>NetCore</CLRSupport>
                <ConfigurationType>DynamicLibrary</ConfigurationType>
                <RestoreProjectStyle>Unknown</RestoreProjectStyle>
              </PropertyGroup>
              <Import Project="$(MSBuildToolsPath)/NuGet.targets" />
              <Target Name="Build" />
            </Project>
            """);
        var result = DotnetRun(args);
        var output = result.Output;
        Assert.NotEqual(0, result.Code);
        Assert.Contains("existing locks were left unchanged", output);
        Assert.Contains("bridge/Bridge.vcxproj (RestoreProjectStyle=Unknown)", output);
        Assert.Equal(manifest, Read("nuget.lock.json"));
        Assert.Equal(managedLock, Read("packages.lock.json"));
        Assert.False(File.Exists(PathOf("bridge/packages.lock.json")));
    }

    [Fact]
    public void FSharpProjectsInSharedDirectoryGetDistinctNativeLocks()
    {
        Write("Directory.Build.props", "<Project><PropertyGroup><BaseIntermediateOutputPath>obj/$(MSBuildProjectName)/</BaseIntermediateOutputPath></PropertyGroup></Project>");
        Write("NuGet.Config", EmptySources);
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
              <TargetFramework>net11.0</TargetFramework><DisableImplicitFSharpCoreReference>true</DisableImplicitFSharpCoreReference>
            </PropertyGroup>
            """;
        Write("Library.fsproj", project + "</Project>");
        Write("App.fsproj", project + """<ItemGroup><ProjectReference Include="Library.fsproj" /></ItemGroup></Project>""");
        ExpectSuccess(Update(Root, "App.fsproj"));
        Assert.True(File.Exists(PathOf("packages.App.lock.json")));
        Assert.True(File.Exists(PathOf("packages.Library.lock.json")));
        Assert.False(Path.Exists(PathOf("packages.lock.json")));
    }

    [Fact]
    public void WindowsRestoreImportsBundledVersionsFromDeepSdkRoot()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var staging = new TemporaryFolder();
        // Bazel's repository cache can put the bundled props beyond MAX_PATH.
        // Link the contents so resolving the SDK root retains the long path.
        string sdk = staging.At(new string('x', Math.Max(1, 209 - staging.Root.Length)));
        Directory.CreateDirectory(sdk);
        foreach (string dir in Directory.EnumerateDirectories(SDK))
            Directory.CreateSymbolicLink(Path.Combine(sdk, Path.GetFileName(dir)), Path.GetFullPath(dir));
        File.Copy(Dotnet, Path.Combine(sdk, "dotnet.exe"));
        Write("NuGet.Config", EmptySources);
        Write("App.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        ExpectSuccess([Runner, "nuget-update", Root, sdk, "App.csproj", "--sdk-version", SdkVersion, "--no-http-cache"]);
        Assert.True(File.Exists(PathOf("packages.lock.json")));
    }

    [Fact]
    public void RestoreIgnoresWindowsMachineSettings()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        Write("machine/NuGet/Config/host.config", "<invalid");
        Write("app/NuGet.Config", EmptySources);
        Write("app/App.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        ExpectSuccess(Update(PathOf("app"), "App.csproj"), new Dictionary<string, string?>
        {
            ["ProgramFiles(x86)"] = PathOf("machine"),
            ["ProgramFiles"] = PathOf("machine")
        });
    }

    [Fact]
    public void RestoreDisablesAmbientMSBuildServer()
    {
        Write("NuGet.Config", EmptySources);
        Write("App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <Target Name="CheckServerIsolation" BeforeTargets="Restore">
                <Error Condition="'$(MSBUILDUSESERVER)' != '0'" Text="Restore must not use an ambient MSBuild server" />
              </Target>
            </Project>
            """);
        ExpectSuccess(Update(Root, "App.csproj"), new Dictionary<string, string?>
        {
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "true",
            ["MSBUILDUSESERVER"] = "1"
        });
    }

    [Fact]
    public void RestoreKeepsNestedConfigAndLockPathsLogical()
    {
        Write("NuGet.Config", EmptySources);
        Write("src/lib/NuGet.Config", EmptySources);
        Write("src/lib/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        var args = Update(Root, "src/lib/App.csproj");
        ExpectSuccess(args);
        var manifest = ReadJson("nuget.lock.json");
        Assert.NotNull(manifest["configDigests"]!["src/lib/NuGet.Config"]);
        Assert.Contains("src/lib/packages.lock.json", manifest["lockFiles"]!.AsArray().Select(item => item!.GetValue<string>()));
        ExpectSuccess([.. args, "--check"]);
    }

    [Fact]
    public void RestorePreservesAuthoredConfigSpellingAndChecksContents()
    {
        Write("nuget.config", EmptySources);
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            """;
        Write("App.csproj", project + "</Project>");
        ExpectSuccess(Update(Root, "App.csproj"));
        var original = Read("nuget.lock.json");
        Assert.Contains("\"nuget.config\"", original);
        Write("App.csproj", project + """
              <Target Name="ChangeConfig" AfterTargets="Restore">
                <WriteLinesToFile File="nuget.config" Lines="&lt;!-- changed --&gt;" />
              </Target>
            </Project>
            """);
        var result = DotnetRun(Update(Root, "App.csproj"));
        Assert.NotEqual(0, result.Code);
        Assert.Contains("NuGet config changed", result.Output);
        Assert.Equal(original, Read("nuget.lock.json"));
        Assert.Equal(EmptySources, Read("nuget.config"));

        if (!File.Exists(PathOf("NuGet.Config")))
        {
            Write("NuGet.Config", EmptySources);
            var ambiguous = DotnetRun(Update(Root, "App.csproj"));
            Assert.NotEqual(0, ambiguous.Code);
            Assert.Contains("unambiguous authored root", ambiguous.Output);
            Assert.Equal(original, Read("nuget.lock.json"));
        }
    }
}
