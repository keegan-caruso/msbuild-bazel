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
        foreach (var file in new[] { "global.json", ".bazelversion", "scripts/toolchains.json", "scripts/toolchain-pins.sh", "scripts/starlark-tools.json" })
            File.Copy(Path.Combine(Repository, file), PathOf(file));
        Directory.CreateDirectory(PathOf("sdk"));
        var version = JsonNode.Parse(Read("global.json"))!["sdk"]!["version"]!.GetValue<string>();
        probe.Install(FakeDotnet, version);
        var bazel = PathOf(OperatingSystem.IsWindows() ? "bazel.exe" : "bazel");
        probe.Install(bazel, "bazel 9.3.3");
        environment = new()
        {
            ["DOTNET_ROOT"] = PathOf("sdk"), ["RULES_MSBUILD_BAZEL"] = bazel, ["USE_BAZEL_VERSION"] = "9.3.3"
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
        var result = Run(Dotnet, [Tool("Tooling"), Root, "check", "--toolchain-only"], env: environment);
        Assert.True((result.Code == 0) == (error == null), result.Stdout + result.Stderr);
        if (error != null)
            Assert.Contains(error, result.Stderr);
        return result.Stdout;
    }

    [Fact]
    public void SelectedVersionsWithoutPreparation() => Assert.Contains("Toolchain checks passed", Check());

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

    [Fact]
    public void ShellPinDriftIsRejected()
    {
        Write("scripts/toolchain-pins.sh", "");
        Check("Bootstrap pin differs");
    }

    [Fact]
    public void PinMustBeActiveAndAssignedToTheRightPlatform()
    {
        const string path = "scripts/toolchain-pins.sh";
        var pins = Read(path);
        var hashes = pins.Split('\n').Where(line => line.TrimStart().StartsWith("dotnet_sha256=", StringComparison.Ordinal)).ToArray();
        Write(path, pins.Replace(hashes[0], "#" + hashes[0]));
        Check("Bootstrap pin differs");
        Write(path, pins.Replace(hashes[0], "PLACEHOLDER").Replace(hashes[1], hashes[0]).Replace("PLACEHOLDER", hashes[1]));
        Check("Bootstrap pin differs");
    }
}
