public sealed class CiDispatch : ToolFixture
{
    private const string Check = "scripts/check-dotnet.sh";
    private const string Acceptance = "tests/graph_build/acceptance.py";

    public CiDispatch()
    {
        Write(".bazelversion", "9.3.3\n");
        Directory.CreateDirectory(PathOf("scripts"));
        string repository = Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_ROOT") ?? Environment.CurrentDirectory;
        foreach (string script in new[] { "ci-linux.sh", "env.sh", "validation.sh" })
            File.Copy(Path.Combine(repository, "scripts", script), PathOf("scripts", script));

        // A short shebang avoids kernel path limits under nested sandbox directories.
        foreach (string command in new[] { "git", "bash", "python3" })
        {
            string stub = PathOf("commands", command);
            Write($"commands/{command}", """
                #!/bin/sh
                printf '%s\0' "$@" >> "$CI_TEST_LOG"
                for arg do
                    if [ "$arg" = "$CI_TEST_FAIL" ]; then exit 17; fi
                done
                """ + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private string[] Phase(string scope, int expected = 0, string fail = "")
    {
        // Start real Bash before putting the recording commands on PATH.
        const string dispatch = """
            export PATH="$PWD/commands:$PATH" TMPDIR="$PWD" CI_TEST_LOG="$PWD/commands.log"
            exec "$BASH" scripts/ci-linux.sh "$1"
            """;
        var result = Run("bash", ["-c", dispatch, "dispatch", scope], Root,
            new Dictionary<string, string?> { ["CI_TEST_FAIL"] = fail });
        Assert.True(result.Code == expected, $"Exit {result.Code}: {result.Stdout}{result.Stderr}");
        return File.Exists(PathOf("commands.log")) ? Read("commands.log").Split('\0', StringSplitOptions.RemoveEmptyEntries) : [];
    }

    [Fact]
    public void QuickOmitsAcceptance()
    {
        var args = Phase("quick");
        Assert.Contains(Check, args);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            foreach (var suite in new[] { "benchmarks_tests", "bootstrap_tests", "source_sdk_tests" })
                Assert.Single(args, arg => arg == "//tests/suites:" + suite);
            Assert.DoesNotContain("tests/ci", args);
            Assert.DoesNotContain("tests/bootstrap", args);
            Assert.DoesNotContain("tests/benchmarks", args);
        }
        Assert.Contains("scripts/check-analysis.sh", args);
        Assert.Contains("tests/sdk_repository", args);
        Assert.DoesNotContain(Acceptance, args);
    }

    [Fact]
    public void FullRunsAcceptanceOnce()
    {
        var args = Phase("full");
        Assert.Single(args, arg => arg == Check);
        Assert.Single(args, arg => arg == Acceptance);
    }

    [Fact]
    public void QuickFailureStopsFull() => Assert.DoesNotContain(Acceptance, Phase("full", 17, Check));

    [Fact]
    public void AcceptanceDoesNotRepeatQuick()
    {
        var args = Phase("acceptance");
        Assert.DoesNotContain(Check, args);
        Assert.Contains(Acceptance, args);
    }

    [Fact]
    public void UnknownScopeRunsNothing() => Assert.Empty(Phase("typo", 2));
}
