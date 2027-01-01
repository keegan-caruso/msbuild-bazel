using System.Text.RegularExpressions;
using RulesMSBuild;

public sealed class LauncherStaging : ToolFixture
{
    [Fact]
    public void StagesTreesAndEmptyCompilerInputsWithoutOverwritingFiles()
    {
        Write("input/sub dir/app.cs", "source");
        Staging.Input(PathOf("input"), Root, "workspace/tree");
        Staging.Input("", Root, "workspace/empty.cs");
        Assert.Throws<InvalidDataException>(() => Staging.Input("", Root, "workspace/tree/sub dir/app.cs"));
        Assert.Equal("source", Read("workspace/tree/sub dir/app.cs"));
        Assert.Empty(Read("workspace/empty.cs"));
    }

    [Fact]
    public void RejectsEscapingDestinationsAndUnrelatedRuntimeFiles()
    {
        Assert.Throws<InvalidDataException>(() => Staging.Input("", PathOf("workspace"), "../escape"));
        Write("manifest", $"{PathOf("sdk")}\n{PathOf("output")}\n{PathOf("sdk-extra")}/dotnet\n");
        Assert.Throws<InvalidDataException>(() => Staging.Runtime(PathOf("manifest")));
        Assert.False(File.Exists(PathOf("escape")));
    }

    [Fact]
    public void MetadataRequiresExactIndexAndTreeMembership()
    {
        Write("tree/app.deps.json", "{}");
        Write("index", "[]\n");
        Write("app.dll", "app");
        int Copy(string expected) => Staging.Metadata(PathOf("tree"), PathOf("index"), expected,
            PathOf("app.dll"), PathOf("out"), ["app.deps.json"]);

        Assert.Throws<InvalidDataException>(() => Copy("[1]"));
        Assert.Equal(0, Copy("[]"));
        Assert.Equal("app", Read("out/app.dll"));
        Assert.Equal("{}", Read("out/app.deps.json"));
        Write("tree/extra", "");
        Assert.Throws<InvalidDataException>(() => Copy("[]"));
    }

    [Fact]
    public void ScratchRespectsBaseDirectoryAndCleansUp()
    {
        var baseDir = Directory.CreateDirectory(PathOf("scratch-base")).FullName;
        string created;
        using (var scratch = new Scratch(baseDir, "msbuild-test-"))
        {
            created = scratch.Root;
            Assert.Equal(baseDir, Path.GetDirectoryName(created));
            Assert.StartsWith("msbuild-test-", Path.GetFileName(created));
            File.WriteAllText(Path.Combine(created, "item.txt"), "data");
        }
        Assert.False(Directory.Exists(created));
        Assert.Empty(Directory.EnumerateFileSystemEntries(baseDir));
    }

    [Fact]
    public void ScratchCleansReadOnlyDirectoriesWithoutChangingLinkedInputs()
    {
        if (OperatingSystem.IsWindows()) return;
        var input = Directory.CreateDirectory(PathOf("input")).FullName;
        var mode = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        try
        {
            File.SetUnixFileMode(input, mode);
            using (var scratch = Scratch.ForAction(Root, ".scratch"))
            {
                Write(".scratch/.objects/input", "data");
                var objects = Path.Combine(scratch.Root, ".objects");
                Directory.CreateSymbolicLink(Path.Combine(objects, "linked"), input);
                File.SetUnixFileMode(objects, mode);
                File.SetUnixFileMode(scratch.Root, mode);
            }
            Assert.False(Directory.Exists(PathOf(".scratch")));
            Assert.Equal(mode, File.GetUnixFileMode(input));
        }
        finally
        {
            File.SetUnixFileMode(input, mode | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void ActionScratchUsesAFixedPathAndNeverReusesAnExistingDirectory()
    {
        var output = PathOf("output");
        using (var scratch = Scratch.ForAction(output, ".bootstrap"))
        {
            Assert.Equal(Path.Combine(output, ".bootstrap"), scratch.Root);
            Write("output/.bootstrap/owned", "data");
            Assert.Throws<IOException>(() => Scratch.ForAction(output, ".bootstrap"));
            Assert.Equal("data", Read("output/.bootstrap/owned"));
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(output));
    }

    [Fact]
    public void IsolatedDotnetAppliesCanonicalServerAndWindowsProfileVariables()
    {
        var env = new Dictionary<string, string?>
        {
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "true",
            ["MSBUILDUSESERVER"] = "1",
            ["MSBUILDDISABLENODEREUSE"] = "0",
        };
        IsolatedDotnet.Apply(env);
        Assert.Equal("false", env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]);
        Assert.Equal("1", env["DOTNET_CLI_TELEMETRY_OPTOUT"]);
        Assert.Equal("false", env["DOTNET_CLI_USE_MSBUILD_SERVER"]);
        Assert.Equal("true", env["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"]);
        Assert.Equal("false", env["DOTNET_GENERATE_ASPNET_CERTIFICATE"]);
        Assert.Equal("1", env["DOTNET_NOLOGO"]);
        Assert.Equal("1", env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"]);
        Assert.Equal("1", env["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal("0", env["MSBUILDUSESERVER"]);

        var scratch = PathOf("win-scratch");
        IsolatedDotnet.ApplyWindowsProfile(env, scratch, isWindows: false);
        Assert.False(env.ContainsKey("PROGRAMFILES"));
        Assert.False(env.ContainsKey("PROGRAMFILES(X86)"));

        IsolatedDotnet.ApplyWindowsProfile(env, scratch, isWindows: true);
        Assert.Equal(scratch, env["USERPROFILE"]);
        Assert.Equal(Path.Combine(scratch, "PROGRAMFILES"), env["PROGRAMFILES"]);
        Assert.Equal(Path.Combine(scratch, "programfiles-x86"), env["PROGRAMFILES(X86)"]);
        Assert.True(Directory.Exists(env["PROGRAMFILES"]));
        Assert.True(Directory.Exists(env["PROGRAMFILES(X86)"]));
        Assert.Equal(Path.Combine(scratch, "packages"), env["NUGET_PACKAGES"]);
    }

    [Fact]
    public void IsolatedDotnetMatchesStarlark()
    {
        var expected = IsolatedDotnet.Canonical.ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);
        Assert.NotEmpty(expected);

        var defaultsText = File.ReadAllText(Path.Combine(Repository, "msbuild/private/defaults.bzl"));
        var block = Regex.Match(defaultsText, @"DOTNET_ISOLATED_ENV\s*=\s*\{(?<body>[^}]+)\}", RegexOptions.Singleline);
        Assert.True(block.Success, "Missing DOTNET_ISOLATED_ENV in defaults.bzl");
        var starlark = Regex.Matches(block.Groups["body"].Value, @"""(?<k>[^""]+)""\s*:\s*""(?<v>[^""]+)""")
            .ToDictionary(match => match.Groups["k"].Value, match => match.Groups["v"].Value, StringComparer.Ordinal);
        Assert.Equal(expected, starlark);
    }

    [Fact]
    public void DiscoversSiblingLaunchRequestWithoutRunEnvironment()
    {
        Write("bin/app.exe", "pe");
        Write("bin/app.launch.json", "{}");
        Directory.CreateDirectory(PathOf("bin/app.exe.runfiles"));
        var previous = new[] { "RULES_MSBUILD_LAUNCH_REQUEST", "RUNFILES_MANIFEST_FILE", "RUNFILES_DIR", "RUNFILES_MANIFEST_ONLY", "TEST_SRCDIR" }
            .ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in previous.Keys)
                Environment.SetEnvironmentVariable(key, null);
            Assert.True(RulesMSBuild.Runfiles.TryResolveLaunchRequest(PathOf("bin/app.exe"), out var requestPath, out _, out var context));
            Assert.Equal(PathOf("bin/app.launch.json"), requestPath);
            Assert.Equal(Path.GetFullPath(PathOf("bin/app.exe.runfiles")), context);

            Write("bin/app.exe.runfiles_manifest", $"repo/item {PathOf("stale")}\n");
            var root = Directory.CreateDirectory(PathOf("tree")).FullName;
            Environment.SetEnvironmentVariable("TEST_SRCDIR", root);
            var files = RulesMSBuild.Runfiles.ForLauncher(out context, PathOf("bin/app.exe"));
            Assert.Equal(root, context);
            Assert.Equal(PathOf("tree", "repo", "item"), files.Resolve("repo/item"));

            Environment.SetEnvironmentVariable("RUNFILES_DIR", root);
            Environment.SetEnvironmentVariable("RUNFILES_MANIFEST_ONLY", "1");
            Assert.Throws<InvalidDataException>(() => RulesMSBuild.Runfiles.ForLauncher(out _, PathOf("bin/plain.exe")));
            Write("tree/MANIFEST", $"repo/item {PathOf("manifest-item")}\n");
            files = RulesMSBuild.Runfiles.ForLauncher(out context, PathOf("bin/app.exe"));
            Assert.Equal(PathOf("tree", "MANIFEST"), context);
            Assert.Equal(PathOf("manifest-item"), files.Resolve("repo/item"));

            Write("bin/plain.exe", "pe");
            Assert.False(RulesMSBuild.Runfiles.TryResolveLaunchRequest(PathOf("bin/plain.exe"), out _, out _, out _));
            foreach (var executable in new[] { "dotnet", "DOTNET.EXE", "ArtifactTools", "artifacttools.exe", "app.dll", "app" })
            {
                Write("bin/" + Path.ChangeExtension(executable, ".launch.json"), "{}");
                Assert.False(Runfiles.TryResolveLaunchRequest(PathOf("bin/" + executable), out _, out _, out _));
            }
            Environment.SetEnvironmentVariable("RULES_MSBUILD_LAUNCH_REQUEST", "repo/item");
            Assert.False(Runfiles.TryResolveLaunchRequest(PathOf("bin/dotnet.exe"), out _, out _, out _));
            Assert.True(Runfiles.TryResolveLaunchRequest(PathOf("bin/app.exe"), out requestPath, out _, out _));
            Assert.Equal(PathOf("manifest-item"), requestPath);
            Assert.Null(Environment.GetEnvironmentVariable("RULES_MSBUILD_LAUNCH_REQUEST"));
        }
        finally
        {
            foreach (var (key, value) in previous)
                Environment.SetEnvironmentVariable(key, value);
        }
    }
}
