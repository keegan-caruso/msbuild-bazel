using System.Diagnostics;

public sealed class ToolChecks : ToolFixture
{
    private void Executable(string relative, string body)
    {
        Write(relative, "#!/usr/bin/env bash\nset -euo pipefail\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(PathOf(relative), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public void CaptureDrainsBothPipesAndClosesInput()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses a POSIX shell probe.");
        var start = new ProcessStartInfo("bash", ["-c", """
            printf '%s' "$1"
            printf '%131072s' x >&2
            printf '%131072s' y
            cat
            exit 17
            """, "probe", "value with 'quotes'"]) { RedirectStandardInput = true };
        var (code, stdout, stderr) = ProcessCapture.Run(start, TimeSpan.FromSeconds(15), "input");
        Assert.Equal(17, code);
        Assert.Equal("value with 'quotes'" + "y".PadLeft(131072) + "input", stdout);
        Assert.Equal("x".PadLeft(131072), stderr);
    }

    [Fact]
    public void VersionProbesRespectExplicitOverrides()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses POSIX shell probes.");
        Executable("sdk/dotnet", "echo 11.0.101");
        Executable("bazel", "echo 'bazel 9.4.0- (@non-git)'");
        Dictionary<string, string?> env = new()
        {
            ["TEST_TMPDIR"] = Root,
            ["RULES_MSBUILD_DOTNET_ROOT"] = PathOf("sdk"),
            ["DOTNET_ROOT"] = PathOf("missing"),
            ["RULES_MSBUILD_BAZEL"] = PathOf("bazel"),
            ["RULES_MSBUILD_BAZELISK"] = PathOf("missing"),
            ["USE_BAZEL_VERSION"] = "9.4.0"
        };
        void Probe(string? failure = null)
        {
            var result = Run("bash", [Path.Combine(Repository, "tests/suites/check_toolchain.sh"),
                PathOf("sdk/dotnet"), "11.0.101", "0.0.0", "9.4.0"], Root, env);
            result.Check(failure == null);
            if (failure != null) Assert.Contains(failure, result.Stderr);
        }
        Probe();
        env["RULES_MSBUILD_BAZEL"] = null;
        env["RULES_MSBUILD_BAZELISK"] = PathOf("bazel");
        env["USE_BAZEL_VERSION"] = "";
        Probe();
        env["USE_BAZEL_VERSION"] = "0.0.0";
        Probe("Bazel version differs");
        env["USE_BAZEL_VERSION"] = null;
        env["RULES_MSBUILD_DOTNET_ROOT"] = null;
        env["DOTNET_ROOT"] = PathOf("sdk");
        Probe();
        Executable("sdk/dotnet", "echo 0.0.0");
        Probe("SDK version differs");
    }

    [Fact]
    public void ManagedAndReleaseScriptsHandleNoisyStdoutCrlfAndWindowsDotnetExe()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses POSIX shell stubs for uname and bazel.");
        Directory.CreateDirectory(PathOf("scripts"));
        File.Copy(Path.Combine(Repository, "scripts/managed.sh"), PathOf("scripts/managed.sh"));
        File.Copy(Path.Combine(Repository, "scripts/release-native-tools.sh"), PathOf("scripts/release-native-tools.sh"));
        // 1. managed.sh selects the last non-empty line without CR from Bazelisk stdout.
        Executable("fake-sdk/dotnet", """printf '%s\n' "$@" > "$CAPTURE" """);
        Executable("fake-bazel", $$"""printf 'Downloading Bazel...\r\n\r\n%s\r\n' '{{PathOf("fake-sdk")}}' """);
        var env = new Dictionary<string, string?>
        {
            ["RULES_MSBUILD_DOTNET_ROOT"] = null,
            ["RULES_MSBUILD_BAZEL"] = PathOf("fake-bazel"),
            ["CAPTURE"] = PathOf("managed-args"),
        };
        Run("bash", [PathOf("scripts/managed.sh"), "tests/managed/ManagedTests.csproj", "-class", "ToolChecks"], Root, env).Check();
        Assert.Equal(["run", "--project", "tests/managed/ManagedTests.csproj", "-c", "Release", "--", "-class", "ToolChecks"],
            File.ReadAllLines(PathOf("managed-args")));

        // 2. managed.sh selects dotnet.exe under Git Bash / MSYS2 when bare dotnet is absent.
        Executable("win-sdk/dotnet.exe", """printf 'win-exe:%s\n' "$*" > "$CAPTURE" """);
        Executable("stub-bin/uname", "echo MINGW64_NT-10.0");
        var winEnv = new Dictionary<string, string?>
        {
            ["RULES_MSBUILD_DOTNET_ROOT"] = PathOf("win-sdk"),
            ["CAPTURE"] = PathOf("win-args"),
            ["PATH"] = PathOf("stub-bin") + ":" + Environment.GetEnvironmentVariable("PATH"),
        };
        Run("bash", [PathOf("scripts/managed.sh"), "tests/managed/ManagedTests.csproj", "-class", "Observations"], Root, winEnv).Check();
        Assert.Contains("win-exe:run --project tests/managed/ManagedTests.csproj", Read("win-args"));

        // 3. release-native-tools.sh strips CR from cquery output and RID.
        Write("bundle/RID", "win-x64\r\n");
        Write("bundle/rules-msbuild-tools-win-x64.tar.gz", "archive");
        Executable("fake-release-bazel", $$"""
            if [[ "$1" == cquery ]]; then
                printf '%s\r\n' '{{PathOf("bundle")}}'
            fi
            """);
        var releaseOut = PathOf("release-out");
        Run("bash", [PathOf("scripts/release-native-tools.sh"), releaseOut], Root,
            new Dictionary<string, string?> { ["RULES_MSBUILD_BAZEL"] = PathOf("fake-release-bazel") }).Check();
        Assert.True(File.Exists(Path.Combine(releaseOut, "rules-msbuild-tools-win-x64.tar.gz")));
    }
}
