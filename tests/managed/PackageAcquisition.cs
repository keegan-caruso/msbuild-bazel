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
        var result = DotnetRun([Runner, "init", PathOf("source"), SelectedSdk,
            "--solution", "Desktop.sln"]);
        result.Reject("native/Text.vcxproj");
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

    [Fact]
    public void NuGetUpdateRequiresOneExplicitCachePolicy()
    {
        var cache = PathOf("http");
        string[] command = UpdateArguments(Root, "App.csproj");
        const string error = "Choose exactly one of --http-cache <directory> or --no-http-cache";
        DotnetRun(command, env: new Dictionary<string, string?> { ["CI"] = "true", ["NUGET_HTTP_CACHE_PATH"] = cache }).Reject(error);
        DotnetRun(command, env: new Dictionary<string, string?> { ["BUILD_WORKSPACE_DIRECTORY"] = Root }).Reject(error);
        DotnetRun([.. command, "--http-cache", cache, "--no-http-cache"]).Reject(error);
        DotnetRun([.. command, "--no-http-cache", "--no-http-cache"]).Reject("--no-http-cache");
        DotnetRun([.. command, "--http-cache", cache, "--http-cache=" + cache]).Reject("--http-cache");
        Assert.False(Path.Exists(cache));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcquisitionFollowsHttpCachePolicyWithoutChangingLocks(bool persistent)
    {
        await using var feed = new PackageFeed();
        WritePackageProject(feed);
        string cache = PathOf("http");
        string ambient = PathOf("ambient");
        var environment = new Dictionary<string, string?> { ["NUGET_HTTP_CACHE_PATH"] = ambient };
        var command = UpdateArguments(PathOf("source"), "App.csproj");
        string[] policy = persistent ? ["--http-cache", cache] : ["--no-http-cache"];
        ExpectSuccess([.. command, .. policy], environment);
        var locks = new[] { "nuget.lock.json", "packages.lock.json" }
            .ToDictionary(name => PathOf("source", name), name => Bytes("source", name));
        Assert.Equal(1, feed.Downloads);
        var exported = PathOf("distdir", PackageName);
        Assert.Equal(feed.Package, File.ReadAllBytes(exported));
        File.Delete(exported);

        string[] check = [.. command, persistent ? "--http-cache=" + cache : "--no-http-cache", "--check"];
        ExpectSuccess(check, environment);
        Assert.Equal(persistent ? 1 : 2, feed.Downloads);
        foreach (var (file, expected) in locks)
            Assert.Equal(expected, File.ReadAllBytes(file));
        bool cached = Directory.Exists(cache) && Directory.EnumerateFiles(cache, "nupkg_fixture.cache.1.0.0.dat", SearchOption.AllDirectories).Any();
        Assert.Equal(persistent, cached);
        Assert.False(Path.Exists(ambient));
        Assert.False(Path.Exists(PathOf("source/bin")));
        Assert.False(Path.Exists(PathOf("source/obj")));
        Assert.Equal(feed.Package, File.ReadAllBytes(exported));

        byte[] corrupt = "corrupt"u8.ToArray();
        File.WriteAllBytes(exported, corrupt);
        DotnetRun(check, env: environment).Reject("NuGet distdir archive differs");
        Assert.Equal(corrupt, File.ReadAllBytes(exported));
    }

    // Bind the OS-assigned port once. Serve a single flat-container package without HTTP.sys reservations.
}
