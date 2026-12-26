public sealed class PackageAcquisition : NuGetFixture
{
    private void WritePackageProject(PackageFeed feed)
    {
        Write("source/NuGet.Config", $"""
            <configuration>
              <packageSources>
                <clear/>
                <add key="fixture" value="{feed.Address}/index.json" allowInsecureConnections="true"/>
              </packageSources>
            </configuration>
            """);
        Write("source/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Fixture.Cache" Version="1.0.0"/></ItemGroup>
            </Project>
            """);
        Write("source/Code.cs", "public class C {}");
    }

    [Fact]
    public void InitReportsUnsupportedSolutionProjectsBeforeEvaluation()
    {
        Write("source/MODULE.bazel", "module(name = \"sample\")");
        Write("source/Desktop.sln", """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "App", "App.csproj", "{A137A0A8-4B0C-4C09-8320-62979E8A025B}"
            EndProject
            Project("{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}") = "Text", "native/Text.vcxproj", "{8CC52C34-45B8-4183-A3B4-A24450CA5368}"
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Build", "tools/Build.msbuildproj", "{CF4DAD86-908B-4EEE-8077-0D74B187C5CC}"
            EndProject
            Global
            EndGlobal
            """);
        Write("source/App.csproj", "<Project><Import Project='missing.targets'/></Project>");
        Write("source/native/Text.vcxproj", "<Project />");
        Write("source/tools/Build.msbuildproj", "<Project />");
        var result = Run(Dotnet, [Runner, "init", PathOf("source"), SelectedSdk,
            "--solution", "Desktop.sln"]);
        Assert.NotEqual(0, result.Code);
        Assert.Contains("native/Text.vcxproj", result.Stderr);
        Assert.Contains("tools/Build.msbuildproj", result.Stderr);
        Assert.False(File.Exists(PathOf("source/BUILD.bazel")));
    }

    [Fact]
    public async Task InitDetectsPackageInInnerTargetFramework()
    {
        await using var feed = new PackageFeed();
        WritePackageProject(feed);
        Write("source/MODULE.bazel", "module(name = \"sample\")");
        Write("source/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks></PropertyGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net11.0-windows'">
                <PackageReference Include="Fixture.Cache" Version="1.0.0"/>
              </ItemGroup>
            </Project>
            """);

        ExpectSuccess([Runner, "init", PathOf("source"), SelectedSdk, "--project", "App.csproj"]);
        Assert.Contains("package_lock = \"@nuget//:packages\"", Read("source/BUILD.bazel"));
        Assert.Contains("Fixture.Cache", Read("source/packages.lock.json"));
    }

    [Theory]
    [InlineData("--workspace")]
    [InlineData("--project")]
    public void InitWritesStarlarkProjectPaths(string mode)
    {
        const string path = "A+B/O'Brien&Co.csproj";
        Write("MODULE.bazel", "module(name = \"sample\")");
        Write(path, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");

        string[] selection = mode == "--workspace" ? [mode] : [mode, path];
        ExpectSuccess([Runner, "init", Root, SelectedSdk, .. selection]);
        Assert.Contains($"\"{path}\"", Read("BUILD.bazel"));
    }

    [Fact]
    public async Task InitOmitsUnusedSiblingLockSeeds()
    {
        await using var feed = new PackageFeed();
        WritePackageProject(feed);
        Write("source/MODULE.bazel", "module(name = \"sample\")");
        Write("source/Unused.csproj", Read("source/App.csproj"));
        Write("source/Existing.csproj", Read("source/App.csproj"));
        Write("source/packages.Existing.lock.json", "{}");

        // Force a longer SDK path than the temporary Windows view used by Init.
        var sdkLink = Directory.CreateSymbolicLink(PathOf("linked-sdk-" + new string('x', 40)), SDK);
        try
        {
            ExpectSuccess([Runner, "init", PathOf("source"), Path.Combine(sdkLink.FullName, "sdk", SdkVersion), "--project", "App.csproj"]);
        }
        finally
        {
            sdkLink.Delete();
        }
        Assert.True(File.Exists(PathOf("source/packages.App.lock.json")));
        Assert.False(File.Exists(PathOf("source/packages.Unused.lock.json")));
        Assert.Equal("{}", Read("source/packages.Existing.lock.json"));
        var graph = Read("source/graph.generated.json");
        Assert.Contains("packages.App.lock.json", graph);
        Assert.Contains("packages.Existing.lock.json", graph);
        Assert.DoesNotContain("packages.Unused.lock.json", graph);
    }

    public enum CacheMode { Explicit, Default, Disabled }

    [Theory]
    [InlineData(CacheMode.Explicit)]
    [InlineData(CacheMode.Default)]
    [InlineData(CacheMode.Disabled)]
    public async Task AcquisitionFollowsHttpCachePolicyWithoutChangingLocks(CacheMode mode)
    {
        await using var feed = new PackageFeed();
        WritePackageProject(feed);
        string home = Directory.CreateDirectory(PathOf("home")).FullName;
        var environment = new Dictionary<string, string?> { ["HOME"] = home, ["XDG_DATA_HOME"] = PathOf("data") };
        if (OperatingSystem.IsMacOS())
            environment["CFFIXED_USER_HOME"] = home;

        string[] command = Update(PathOf("source"), "App.csproj");
        string cache = PathOf("http");
        if (mode == CacheMode.Disabled)
            command = [.. command, "--no-http-cache"];
        else if (mode == CacheMode.Explicit)
            command = [.. command, "--http-cache", cache];
        else
        {
            // The Windows known folder ignores HOME and XDG_DATA_HOME.
            string local = OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)
                : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library/Application Support") : PathOf("data");
            cache = Path.Combine(local, "rules-msbuild", "nuget-http");
        }

        ExpectSuccess(command, environment);
        var locks = new[] { "nuget.lock.json", "packages.lock.json" }
            .ToDictionary(name => PathOf("source", name), name => File.ReadAllBytes(PathOf("source", name)));
        Assert.Equal(1, feed.Downloads);
        var exported = PathOf("distdir", PackageName);
        Assert.Equal(feed.Package, File.ReadAllBytes(exported));
        File.Delete(exported);

        string[] check = [.. command, "--check"];
        ExpectSuccess(check, environment);
        Assert.Equal(mode == CacheMode.Disabled ? 2 : 1, feed.Downloads);
        foreach (var (file, expected) in locks)
            Assert.Equal(expected, File.ReadAllBytes(file));
        bool cached = Directory.Exists(cache) && Directory.EnumerateFiles(cache, "nupkg_fixture.cache.1.0.0.dat", SearchOption.AllDirectories).Any();
        Assert.Equal(mode != CacheMode.Disabled, cached);
        Assert.False(Path.Exists(PathOf("source/bin")));
        Assert.False(Path.Exists(PathOf("source/obj")));
        Assert.Equal(feed.Package, File.ReadAllBytes(exported));

        byte[] corrupt = "corrupt"u8.ToArray();
        File.WriteAllBytes(exported, corrupt);
        var rejected = Run(Dotnet, check, env: environment);
        Assert.NotEqual(0, rejected.Code);
        Assert.Contains("NuGet distdir archive differs", rejected.Stderr);
        Assert.Equal(corrupt, File.ReadAllBytes(exported));
    }

    // Bind the OS-assigned port once. Serve a single flat-container package without HTTP.sys reservations.
}
