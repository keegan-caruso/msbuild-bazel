using System.Text.Json.Nodes;

public sealed class ToolChecks : ToolFixture, IClassFixture<ToolChecks.VersionProbe>
{
    // Native apphosts let the Windows checks run without a shell or script association.
    public sealed class VersionProbe : ToolFixture
    {
        public VersionProbe()
        {
            if (!OperatingSystem.IsWindows())
                return;
            Write("Probe.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net11.0</TargetFramework>
                    <UseAppHost>true</UseAppHost>
                  </PropertyGroup>
                </Project>
                """);
            Write("Program.cs", """System.Console.WriteLine(System.IO.File.ReadAllText(System.Environment.ProcessPath + ".version"));""");
            var build = Run(Dotnet, ["build", PathOf("Probe.csproj"), "-p:UseSharedCompilation=false", "-p:NuGetAudit=false", "--nologo"],
                env: new Dictionary<string, string?>
                {
                    ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false", ["MSBUILDUSESERVER"] = "0", ["MSBUILDDISABLENODEREUSE"] = "1"
                });
            Assert.True(build.Code == 0, build.Stdout + build.Stderr);
        }

        public void Install(string path, string version)
        {
            if (OperatingSystem.IsWindows())
            {
                var output = PathOf("bin/Debug/net11.0");
                foreach (var file in Directory.EnumerateFiles(output))
                    File.Copy(file, Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileName(file)), overwrite: true);
                File.Copy(Path.Combine(output, "Probe.exe"), path, overwrite: true);
                File.WriteAllText(path + ".version", version);
            }
            else
            {
                File.WriteAllText(path, $"#!/bin/sh\necho \"{version}\"\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    private readonly VersionProbe probe;
    private readonly Dictionary<string, string?> environment;
    private string FakeDotnet => PathOf("sdk", Path.GetFileName(Dotnet));

    public ToolChecks(VersionProbe probe)
    {
        this.probe = probe;
        Directory.CreateDirectory(PathOf("scripts"));
        foreach (var file in new[] { "global.json", ".bazelversion", "scripts/toolchains.json" })
            File.Copy(Path.Combine(Repository, file), PathOf(file));
        Directory.CreateDirectory(PathOf("sdk"));
        var version = JsonNode.Parse(Read("global.json"))!["sdk"]!["version"]!.GetValue<string>();
        probe.Install(FakeDotnet, version);
        var bazel = PathOf(OperatingSystem.IsWindows() ? "bazel.exe" : "bazel");
        probe.Install(bazel, "bazel 9.4.0");
        environment = new()
        {
            ["DOTNET_ROOT"] = PathOf("sdk"), ["RULES_MSBUILD_DOTNET_ROOT"] = null, ["RULES_MSBUILD_BAZEL"] = bazel, ["USE_BAZEL_VERSION"] = "9.4.0"
        };
        if (OperatingSystem.IsWindows())
        {
            // Tooling reads the fake root, while the probes run against the real SDK.
            environment["DOTNET_ROOT_X64"] = SDK;
            environment["DOTNET_ROOT_ARM64"] = SDK;
        }
    }

    private string Check(string? error = null)
    {
        var result = Run(Dotnet, [Tool("Tooling"), Root, "check"], env: environment);
        Assert.True((result.Code == 0) == (error == null), result.Stdout + result.Stderr);
        if (error != null)
            Assert.Contains(error, result.Stderr);
        return result.Stdout;
    }

    [Fact]
    public void SelectedVersionsWithoutPreparation() => Assert.Contains("Toolchain checks passed", Check());

    [Fact]
    public void NativeArchiveVerifierCanUseToolchainOnly()
    {
        var result = Run(Dotnet, [Tool("Tooling"), Root, "check", "--toolchain-only"], env: environment);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        Assert.Contains("Toolchain checks passed", result.Stdout);
    }

    [Fact]
    public void BazelOverridePrecedesBazelisk()
    {
        var bazel = environment["RULES_MSBUILD_BAZEL"];
        environment["RULES_MSBUILD_BAZELISK"] = PathOf("unused");
        Check();
        environment["RULES_MSBUILD_BAZEL"] = null;
        environment["RULES_MSBUILD_BAZELISK"] = bazel;
        Check();
    }

    [Fact]
    public void RepositoryPinIgnoresLegacyOverride()
    {
        environment["USE_BAZEL_VERSION"] = null;
        environment["RULES_MSBUILD_BAZEL_VERSION"] = "0.0.0";
        Check();
    }

    [Fact]
    public void EmptyOverrideUsesRepositoryPin()
    {
        environment["USE_BAZEL_VERSION"] = "";
        Check();
    }

    [Fact]
    public void WrongBinaryIsRejected()
    {
        environment["USE_BAZEL_VERSION"] = "0.0.0";
        Check("Bazel version differs");
    }

    [Fact]
    public void WrongSdkIsRejected()
    {
        probe.Install(FakeDotnet, "0.0.0");
        Check("SDK version differs");
    }

    private void Manifest(Action<JsonNode> update)
    {
        var pins = JsonNode.Parse(Read("scripts/toolchains.json"))!;
        update(pins);
        Write("scripts/toolchains.json", pins.ToJsonString());
    }

    [Fact]
    public void ManifestSdkMustMatchRepositoryPin()
    {
        Manifest(pins => pins["dotnet"]!["version"] = "0.0.0");
        Check("Toolchain pins differ");
    }

    [Theory]
    [InlineData("dotnet", "linux-x64")]
    [InlineData("dotnet", "linux-arm64")]
    [InlineData("bazelisk", "win-arm64")]
    [InlineData("bazelisk", "osx-arm64")]
    public void ManifestDownloadsRequireHttpsAndSha256(string tool, string platform)
    {
        var pin = JsonNode.Parse(Read("scripts/toolchains.json"))!;
        JsonNode Download(JsonNode pins) => platform == "linux-x64" ? pins[tool]! : pins[tool]!["platforms"]![platform]!;
        var original = pin.ToJsonString();
        Download(pin)["sha256"] = "invalid";
        Write("scripts/toolchains.json", pin.ToJsonString());
        Check("Invalid tool digest");
        pin = JsonNode.Parse(original)!;
        Download(pin)["url"] = "http://invalid.example/tool";
        Write("scripts/toolchains.json", pin.ToJsonString());
        Check("HTTPS download required");
    }

    [Fact]
    public void ManifestRequiresEverySupportedPlatform()
    {
        Manifest(pins => pins["dotnet"]!["platforms"]!.AsObject().Remove("win-arm64"));
        Check("Missing toolchain platform");
    }

    [Fact]
    public void ExplicitSdkOverrideTakesPrecedence()
    {
        environment["RULES_MSBUILD_DOTNET_ROOT"] = PathOf("sdk");
        environment["DOTNET_ROOT"] = PathOf("unused");
        Check();
    }

    [Fact]
    public void MissingSdkDoesNotFallBackToRepositoryTools()
    {
        environment["DOTNET_ROOT"] = null;
        environment["RULES_MSBUILD_DOTNET_ROOT"] = null;
        Check("Set DOTNET_ROOT or RULES_MSBUILD_DOTNET_ROOT");
    }

    [Fact]
    public void ManagedAndReleaseScriptsHandleNoisyStdoutCrlfAndWindowsDotnetExe()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses POSIX shell stubs for uname and bazel.");
        File.Copy(Path.Combine(Repository, "scripts/managed.sh"), PathOf("scripts/managed.sh"));
        File.Copy(Path.Combine(Repository, "scripts/release-native-tools.sh"), PathOf("scripts/release-native-tools.sh"));
        void Executable(string relative, string body)
        {
            Write(relative, "#!/usr/bin/env bash\nset -euo pipefail\n" + body + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(PathOf(relative), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // 1. managed.sh selects the last non-empty line without CR from Bazelisk stdout.
        Executable("fake-sdk/dotnet", """printf '%s\n' "$@" > "$CAPTURE" """);
        Executable("fake-bazel", $$"""printf 'Downloading Bazel...\r\n\r\n%s\r\n' '{{PathOf("fake-sdk")}}' """);
        var env = new Dictionary<string, string?>
        {
            ["RULES_MSBUILD_DOTNET_ROOT"] = null,
            ["RULES_MSBUILD_BAZEL"] = PathOf("fake-bazel"),
            ["CAPTURE"] = PathOf("managed-args"),
        };
        var managedResult = Run("bash", [PathOf("scripts/managed.sh"), "tests/managed/ManagedTests.csproj", "-class", "ToolChecks"], Root, env);
        Assert.True(managedResult.Code == 0, managedResult.Stdout + managedResult.Stderr);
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
        var winResult = Run("bash", [PathOf("scripts/managed.sh"), "tests/managed/ManagedTests.csproj", "-class", "Observations"], Root, winEnv);
        Assert.True(winResult.Code == 0, winResult.Stdout + winResult.Stderr);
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
        var releaseResult = Run("bash", [PathOf("scripts/release-native-tools.sh"), releaseOut], Root,
            new Dictionary<string, string?> { ["RULES_MSBUILD_BAZEL"] = PathOf("fake-release-bazel") });
        Assert.True(releaseResult.Code == 0, releaseResult.Stdout + releaseResult.Stderr);
        Assert.True(File.Exists(Path.Combine(releaseOut, "rules-msbuild-tools-win-x64.tar.gz")));
    }
}
