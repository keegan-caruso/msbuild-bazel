using System.CommandLine;

namespace RulesMSBuild.Tooling;

internal static class Program
{
    public static int Main(string[] args)
    {
        var repository = new Argument<string>("repository")
        {
            Description = "Repository root directory."
        };
        var toolchainOnly = new Option<bool>("--toolchain-only")
        {
            Description = "Verify toolchain pins and versions without running buildifier."
        };
        var check = new Option<bool>("--check")
        {
            Description = "Run toolchain and Starlark checks after setup-starlark."
        };
        var root = CliHost.CreateRoot("Validate repository toolchain pins, SDK/Bazel versions, and Starlark files.");
        root.Add(repository);
        var validate = CliHost.CreateCommand("check", "Verify toolchain pins, versions and Starlark.");
        validate.Add(toolchainOnly);
        validate.SetAction(result =>
        {
            Run(result.GetRequiredValue(repository), result.GetValue(toolchainOnly), setup: false, check: true);
            return 0;
        });
        root.Add(validate);
        var setup = CliHost.CreateCommand("setup-starlark", "Install the pinned Starlark tools.");
        setup.Add(check);
        setup.Add(toolchainOnly);
        setup.SetAction(result =>
        {
            Run(result.GetRequiredValue(repository), result.GetValue(toolchainOnly), setup: true, check: result.GetValue(check));
            return 0;
        });
        root.Add(setup);
        return CliHost.Run(root, args);
    }

    private static void Run(string repository, bool toolchainOnly, bool setup, bool check)
    {
        var root = PathResolution.RealPath(repository);
        var pins = Json.Read(Path.Combine(root, "scripts/toolchains.json"));
        var version = Json.Read(Path.Combine(root, "global.json"))["sdk"]!.String("version");
        if (pins["dotnet"]!.String("version") != version)
        {
            throw new InvalidDataException("Toolchain pins differ");
        }

        // Compare the active lines in order. The ARM64 Windows case must
        // precede the x64 wildcard, even when uname reports x86_64.
        (string Platform, string Pattern)[] platforms =
        [
            ("linux-x64", "Linux:x86_64"),
            ("linux-arm64", "Linux:aarch64|Linux:arm64"),
            ("win-arm64", "MINGW*ARM64:x86_64|MSYS_NT*ARM64:x86_64|MINGW*:aarch64|MINGW*:arm64|MSYS_NT*:aarch64|MSYS_NT*:arm64"),
            ("win-x64", "MINGW*:x86_64|MSYS_NT*:x86_64"),
            ("osx-arm64", "Darwin:arm64")
        ];
        using var lines = File.ReadLines(Path.Combine(root, "scripts/toolchain-pins.sh"))
            .Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith('#')).GetEnumerator();
        void Expect(string expected)
        {
            if (!lines.MoveNext() || lines.Current != expected)
            {
                throw new InvalidDataException("Bootstrap pin differs from JSON: expected " + expected);
            }
        }
        Expect("case \"$(uname -s):$(uname -m)\" in");
        foreach (var (arch, pattern) in platforms)
        {
            Expect(pattern + ")");
            foreach (var name in new[] { "dotnet", "bazelisk" })
            {
                var pin = pins[name]!;
                var platform = arch == "linux-x64" ? pin : pin["platforms"]?[arch];
                var url = platform.String("url");
                var hash = platform.String("sha256");
                Expect(name + "_version=" + pin.String("version"));
                Expect(name + "_url=" + url);
                Expect(name + "_sha256=" + hash);
                Digest(hash);
                if (!url.StartsWith("https://", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("HTTPS download required");
                }
            }
            Expect(";;");
        }
        Expect("*) echo \"Unsupported bootstrap platform\" >&2; return 1 ;;");
        Expect("esac");
        if (lines.MoveNext())
        {
            throw new InvalidDataException("Bootstrap pin differs from JSON: unexpected trailing statements");
        }

        string? verifiedBuildifier = null;
        if (setup)
        {
            if (toolchainOnly && !check)
            {
                throw new ArgumentException("--toolchain-only is only valid with check");
            }
            verifiedBuildifier = StarlarkTools.Setup(root);
            if (!check)
            {
                return;
            }
        }

        var sdk = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? Path.Combine(root, ".tools/dotnet");
        if (Host.Run(Path.Combine(sdk, "dotnet"), ["--version"], root).Trim() != version)
        {
            throw new InvalidDataException("SDK version differs");
        }

        var bazel = Environment.GetEnvironmentVariable("RULES_MSBUILD_BAZEL") ?? Path.Combine(root, "scripts/bazel-launcher.sh");
        var actual = Host.Run(bazel, ["--version"], root).Trim();
        var selectedBazel = Environment.GetEnvironmentVariable("USE_BAZEL_VERSION");
        var expected = "bazel " + (string.IsNullOrEmpty(selectedBazel) ? File.ReadAllText(Path.Combine(root, ".bazelversion")).Trim() : selectedBazel);
        if (actual != expected && actual != expected + "- (@non-git)")
        {
            throw new InvalidDataException("Bazel version differs: " + actual);
        }

        if (toolchainOnly)
        {
            Console.WriteLine("Toolchain checks passed");
            return;
        }
        var binary = verifiedBuildifier ?? StarlarkTools.Buildifier(root);

        IEnumerable<string> files;
        bool IsStarlark(string path) => path.EndsWith(".bzl", StringComparison.Ordinal) || Path.GetFileName(path) is "BUILD" or "BUILD.bazel" or "MODULE.bazel";
        if (Path.Exists(Path.Combine(root, ".git")))
        {
            files = Host.Run("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], root).Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(IsStarlark).Select(p => Path.Combine(root, p));
        }
        else
        {
            files = Enumerate(root).Where(IsStarlark);
        }

        var selected = files.Distinct().Order(StringComparer.Ordinal).ToArray();
        if (selected.Length == 0)
        {
            throw new InvalidDataException("No Starlark files found");
        }

        // ProjectSync owns generated formatting. Parse these files, but verify their
        // exact contents with the example's sync --check rather than reformatting.
        var generated = selected.Where(path => (Path.GetFileName(path), File.ReadLines(path).FirstOrDefault()) is
            ("graph.generated.bzl", "# Generated by ProjectSync. Edit project inputs, then synchronize again.")).ToArray();
        var authored = selected.Except(generated).ToArray();
        if (authored.Length > 0)
        {
            Host.Run(binary, new[] { "-mode=check", "-lint=warn" }.Concat(authored), root);
        }
        foreach (var path in generated)
        {
            Host.Run(binary, ["-mode=print_if_changed", "-lint=off", path], root);
        }
        Console.WriteLine("Toolchain and Starlark checks passed");
    }
    private static void Digest(string value)
    {
        if (value.Length != 64 || !value.All(char.IsAsciiHexDigitLower))
        {
            throw new InvalidDataException("Invalid tool digest");
        }
    }
    private static IEnumerable<string> Enumerate(string root)
    {
        foreach (var path in Directory.GetFileSystemEntries(root))
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.LinkTarget is not null)
            {
                continue;
            }

            if (!Directory.Exists(path))
            {
                yield return path;
                continue;
            }
            if (Path.GetFileName(path) is ".git" or ".tools" or ".cache" or "artifacts" or "bin" or "obj" or "__pycache__" || Path.GetFileName(path).StartsWith("bazel-", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var file in Enumerate(path))
            {
                yield return file;
            }
        }
    }
}
