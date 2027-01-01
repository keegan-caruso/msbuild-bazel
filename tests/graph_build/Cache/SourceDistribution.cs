using System.Formats.Tar;

// Synthetic revision markers exercise pinned Git source selection, not a release
// or .NET compilation contract. Everything written belongs to this fixture.
internal sealed partial class SourceDistribution : BazelRunner
{
    internal static int Run(string[] arguments)
    {
        var options = new Options(arguments);
        var bazel = GetFullPath(options.Required("bazel"));
        var cache = GetFullPath(options.Required("disk-cache"));
        var directory = options.Paths(1).Single();
        if (!File.Exists(bazel)) throw new ArgumentException("--bazel must name an existing executable");
        new SourceDistribution().Lifecycle(directory, cache, bazel);
        return 0;
    }

    internal void Lifecycle(string directory, string cache, string bazel)
    {
        Fresh(directory);
        Fresh(cache);
        var source = Directory.CreateDirectory(Combine(directory, "source")).FullName;
        var consumer = Directory.CreateDirectory(Combine(directory, "consumer")).FullName;
        var archive = Combine(directory, "tracked-source.tar");
        string Git(string cwd, params string[] args) => base.Run(cwd, args, seconds: 300, executable: "git").Output.Trim();
        Git(Rules, "archive", "HEAD", "--format=tar", "--output=" + archive);
        TarFile.ExtractToDirectory(archive, source, overwriteFiles: false);
        Git(source, "init", "-q");
        var commits = new List<string>();
        foreach (var marker in new[] { "revision-a", "revision-b" })
        {
            var defs = Combine(source, "msbuild/defs.bzl");
            var original = File.ReadAllText(defs).Split("\nLIFECYCLE_TEST_REVISION =", 2)[0];
            File.WriteAllText(defs, original + "\nLIFECYCLE_TEST_REVISION = \"" + marker + "\"\n");
            Git(source, "add", ".");
            Git(source, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", marker);
            commits.Add(Git(source, "rev-parse", "HEAD"));
        }
        File.WriteAllText(Combine(consumer, "BUILD.bazel"), """
            load("@rules_msbuild//msbuild:defs.bzl", "LIFECYCLE_TEST_REVISION", "msbuild_graph")
            load("@rules_msbuild//msbuild/testing:defs.bzl", "sdk_fixture")
            load("@rules_msbuild//msbuild:toolchain.bzl", "msbuild_toolchain")
            msbuild_toolchain(name="fake_sdk",dotnet="sdk/dotnet",runner="Runner.dll",sdk=":sdk_files_components")
            sdk_fixture(name="sdk_files",dotnet="sdk/dotnet",srcs=["sdk/dotnet"])
            toolchain(name="fake_registered",toolchain=":fake_sdk",toolchain_type="@rules_msbuild//msbuild:toolchain_type")
            msbuild_graph(name="graph",contract="contract.json",srcs=["App.csproj"])
            genrule(name="identity",outs=["identity.txt"],cmd="printf '%s' " + LIFECYCLE_TEST_REVISION + " > $@")
            """ + "\n");
        Directory.CreateDirectory(Combine(consumer, "sdk"));
        foreach (var (name, text) in new[] { ("sdk/dotnet", "#!/bin/sh\nexit 1\n"), ("Runner.dll", ""), ("contract.json", "{}"), ("App.csproj", "<Project />") })
            File.WriteAllText(Combine(consumer, name), text);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Combine(consumer, "sdk/dotnet"), (UnixFileMode)0x1ed);
        var report = new List<object>();
        foreach (var (phase, commit, expected, hit) in new[]
        {
            ("install", commits[0], "revision-a", false), ("upgrade", commits[1], "revision-b", false), ("rollback", commits[0], "revision-a", true)
        })
        {
            var module = "module(name=\"lifecycle_consumer\")\n" +
                "bazel_dep(name=\"rules_msbuild\", version=\"0.0.0\")\n" +
                "git_override(module_name=\"rules_msbuild\", remote=" + Literal(new Uri(source + DirectorySeparatorChar).AbsoluteUri.TrimEnd('/')) + ", commit=" + Literal(commit) + ")\n" +
                "register_toolchains(\"//:fake_registered\")\n";
            File.WriteAllText(Combine(consumer, "MODULE.bazel"), module);
            File.WriteAllText(Combine(directory, phase + ".MODULE.bazel"), module);
            string[] startup = ["--ignore_all_rc_files", "--host_jvm_args=-Xmx768m", "--output_base=" + Combine(directory, phase + "-base")];
            string Invoke(string step, params string[] args) => base.Run(consumer, [.. startup, .. args],
                Combine(directory, phase + "." + step + ".log"), seconds: 300, executable: bazel).Output;
            try
            {
                var query = Invoke("aquery", "aquery", "mnemonic(\"MSBuildGraph\", //:graph)", "--output=text", "--jobs=1");
                Require(query.Contains("Mnemonic: MSBuildGraph", StringComparison.Ordinal), "Public graph rule did not analyze");
                var execution = Combine(directory, phase + ".execution.json");
                Invoke("build", "build", "//:identity", "--jobs=1", "--disk_cache=" + cache, "--remote_cache=", "--execution_log_json_file=" + execution);
                var actual = File.ReadAllText(Combine(consumer, "bazel-bin/identity.txt"));
                var actions = ExecutionLog(execution, ["Genrule"], ["mnemonic", "cacheHit"]).ToArray();
                Require(actual == expected && actions.Length == 1 && Hit(actions[0]) == hit,
                    $"{phase}: output={actual}, genrule={Literal(actions)}");
                report.Add(new { phase, commit, output = actual, actionCacheHit = hit });
                Write(Combine(directory, "report.json"), report);
                Console.WriteLine($"{phase} {actual} cacheHit={hit}");
            }
            finally { Invoke("shutdown", "shutdown"); }
        }
    }
}
