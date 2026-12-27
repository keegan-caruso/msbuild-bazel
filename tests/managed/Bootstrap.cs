public sealed class Bootstrap : ToolFixture
{
    public Bootstrap()
    {
        Write(".bazelversion", "9.3.3\n");
        Directory.CreateDirectory(PathOf("scripts"));
        File.Copy(Path.Combine(Repository, "scripts/bazel.sh"), PathOf("scripts/bazel.sh"));
    }

    private string Stub(string name, string body)
    {
        Write(name, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(PathOf(name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return PathOf(name).Replace('\\', '/');
    }

    private string Launch(string? version = null, string? legacy = null)
    {
        Write("generated/.bazelversion", "0.0.0\n");
        // Compare directory identity inside the shell, including Git Bash's POSIX view of Windows paths.
        string bazelisk = Stub("bazelisk", """
            [ "$PWD" -ef "$EXPECTED_WORKSPACE" ] || exit 19
            printf '%s\n' "$USE_BAZEL_VERSION" "$@"
            """);
        string workspace = PathOf("generated");
        var env = new Dictionary<string, string?>
        {
            ["RULES_MSBUILD_BAZEL"] = null,
            ["RULES_MSBUILD_BAZEL_MODE"] = "server",
            ["RULES_MSBUILD_BAZELISK"] = bazelisk,
            ["EXPECTED_WORKSPACE"] = workspace.Replace('\\', '/'),
            ["USE_BAZEL_VERSION"] = version,
            ["RULES_MSBUILD_BAZEL_VERSION"] = legacy
        };
        const string launcher = "../scripts/bazel.sh";
        var result = OperatingSystem.IsWindows()
            ? Run("bash", [launcher, "--batch", "version"], workspace, env)
            : Run(PathOf("scripts/bazel.sh"), ["--batch", "version"], workspace, env);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        string[] lines = result.Stdout.ReplaceLineEndings("\n").Split('\n');
        Assert.Equal(["--batch", "version", ""], lines[1..]);
        return lines[0];
    }

    [Fact]
    public void DefaultIgnoresUnrelatedWorkspacePin() => Assert.Equal("9.3.3", Launch());

    [Fact]
    public void EmptyVersionUsesRepositoryPin() => Assert.Equal("9.3.3", Launch(version: ""));

    [Fact]
    public void BazeliskOverrideSelectsExperimentalVersion() => Assert.Equal("8.8.0", Launch(version: "8.8.0"));

    [Fact]
    public void LegacyOverrideDoesNotReplaceRepositoryPin() => Assert.Equal("9.3.3", Launch(legacy: "8.8.0"));

    [Fact]
    public void BazeliskOverrideTakesPrecedence() => Assert.Equal("8.8.0", Launch(version: "8.8.0", legacy: "9.3.3"));

    private string[] Wrap(string mode, params string[] args)
    {
        string bazel = Stub("fake-bazel", """printf '%s\n' "$@" > "$CAPTURE" """);
        var env = new Dictionary<string, string?>
        {
            ["RULES_MSBUILD_BAZEL"] = bazel,
            ["RULES_MSBUILD_BAZELISK"] = Stub("unused-bazelisk", "exit 99"),
            ["RULES_MSBUILD_BAZEL_MODE"] = mode,
            ["CAPTURE"] = PathOf("arguments").Replace('\\', '/')
        };
        File.Delete(PathOf("arguments"));
        var result = Run("bash", ["scripts/bazel.sh", .. args], Root, env);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        return File.ReadAllLines(PathOf("arguments"));
    }

    [Fact]
    public void DefaultRootIsLeftToBazel()
    {
        Assert.Equal(["query", "//..."], Wrap("server", "query", "//..."));
        string bazelrc = File.ReadAllText(Path.Combine(Repository, ".bazelrc"));
        Assert.Contains("startup --max_idle_secs=120", bazelrc);
        Assert.Contains("test --test_output=errors", bazelrc);
    }

    [Fact]
    public void ExplicitStartupPathsAreForwardedInBatchMode()
    {
        const string outputBase = "--output_base=/tmp/test-base";
        const string userRoot = "--output_user_root=/tmp/test-user";
        Assert.Equal(["--batch", outputBase, userRoot, "version"], Wrap("batch", outputBase, userRoot, "version"));
    }

    [Fact]
    public void VersionIsForwardedWithoutServerStartupOptions()
    {
        foreach (string mode in new[] { "server", "batch" })
            Assert.Equal(["--version"], Wrap(mode, "--version"));
    }

    [Fact]
    public void SystemBazeliskFallbackWorksWithoutSetup()
    {
        Stub("bin/bazelisk", """printf '%s\n' "$USE_BAZEL_VERSION" "$@" """);
        var env = new Dictionary<string, string?>
        {
            ["RULES_MSBUILD_BAZEL"] = null,
            ["RULES_MSBUILD_BAZEL_MODE"] = null,
            ["RULES_MSBUILD_BAZELISK"] = null,
            ["USE_BAZEL_VERSION"] = null,
            ["PATH"] = PathOf("bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
        };
        var result = Run("bash", ["scripts/bazel.sh", "info"], Root, env);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        Assert.Equal(["9.3.3", "info", ""], result.Stdout.ReplaceLineEndings("\n").Split('\n'));
    }
}
