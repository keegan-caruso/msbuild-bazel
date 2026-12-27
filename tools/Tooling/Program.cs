using System.CommandLine;
using System.Diagnostics;

namespace RulesMSBuild.Tooling;

internal static class Program
{
    public static int Main(string[] args)
    {
        var repository = new Argument<string>("repository")
        {
            Description = "Repository root directory."
        };
        var root = CliHost.CreateRoot("Validate repository toolchain pins and SDK/Bazel versions.");
        root.Add(repository);
        var validate = CliHost.CreateCommand("check", "Verify toolchain pins and versions.");
        // The native archive verifier uses the same invocation for current and released tools.
        validate.Add(new Option<bool>("--toolchain-only") { Hidden = true });
        validate.SetAction(result =>
        {
            Check(result.GetRequiredValue(repository));
            return 0;
        });
        root.Add(validate);
        return CliHost.Run(root, args);
    }

    private static void Check(string repository)
    {
        var root = PathResolution.RealPath(repository);
        var pins = Json.Read(Path.Combine(root, "scripts/toolchains.json"));
        var version = Json.Read(Path.Combine(root, "global.json"))["sdk"]!.String("version");
        if (pins["dotnet"]!.String("version") != version)
        {
            throw new InvalidDataException("Toolchain pins differ");
        }

        foreach (var name in new[] { "dotnet", "bazelisk" })
        {
            var pin = pins[name]!;
            foreach (var platform in new[] { "linux-x64", "linux-arm64", "win-arm64", "win-x64", "osx-arm64" })
            {
                var download = platform == "linux-x64" ? pin : pin["platforms"]?[platform];
                if (download is null)
                {
                    throw new InvalidDataException("Missing toolchain platform: " + name + "/" + platform);
                }
                Digest(download.String("sha256"));
                if (!download.String("url").StartsWith("https://", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("HTTPS download required");
                }
            }
        }

        var sdk = Environment.GetEnvironmentVariable("RULES_MSBUILD_DOTNET_ROOT");
        if (string.IsNullOrEmpty(sdk))
        {
            sdk = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        }
        if (string.IsNullOrEmpty(sdk))
        {
            throw new InvalidOperationException("Set DOTNET_ROOT or RULES_MSBUILD_DOTNET_ROOT to the SDK used for checks");
        }
        if (ReadVersion(Path.Combine(sdk, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"), root) != version)
        {
            throw new InvalidDataException("SDK version differs");
        }

        var bazel = Environment.GetEnvironmentVariable("RULES_MSBUILD_BAZEL");
        if (string.IsNullOrEmpty(bazel))
        {
            bazel = Environment.GetEnvironmentVariable("RULES_MSBUILD_BAZELISK");
        }
        if (string.IsNullOrEmpty(bazel))
        {
            bazel = OperatingSystem.IsWindows() ? "bazelisk.exe" : "bazelisk";
        }
        var actual = ReadVersion(bazel, root);
        var selectedBazel = Environment.GetEnvironmentVariable("USE_BAZEL_VERSION");
        var expected = "bazel " + (string.IsNullOrEmpty(selectedBazel) ? File.ReadAllText(Path.Combine(root, ".bazelversion")).Trim() : selectedBazel);
        if (actual != expected && actual != expected + "- (@non-git)")
        {
            throw new InvalidDataException("Bazel version differs: " + actual);
        }

        Console.WriteLine("Toolchain checks passed");
    }

    private static string ReadVersion(string executable, string root)
    {
        var start = new ProcessStartInfo(executable, "--version")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start) ?? throw new IOException("Cannot start " + executable);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Task.WaitAll(stdout, stderr);
        if (process.ExitCode != 0)
        {
            throw new IOException(executable + " failed: " + stdout.Result + stderr.Result);
        }

        return stdout.Result.Trim();
    }

    private static void Digest(string value)
    {
        if (value.Length != 64 || !value.All(char.IsAsciiHexDigitLower))
        {
            throw new InvalidDataException("Invalid tool digest");
        }
    }
}
