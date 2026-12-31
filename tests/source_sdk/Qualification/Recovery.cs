internal sealed partial class Qualification
{
    private static string SdkArchive(string workspace) =>
        Directory.EnumerateFiles(Combine(workspace, "bazel-out"), "sdk.tar.gz", SearchOption.AllDirectories)
            .Single(path => GetFileName(GetDirectoryName(path)) == "archive.generated");

    private void Recover(Options options)
    {
        var cache = options.Value("cache") ?? throw new ArgumentException("--cache is required");
        var stoppedProducerOutputBase = options.Value("seed-output-base");
        var expected = options.Value("runtime-version");
        var smokeOnly = options.Flag("smoke-only");
        var downloadOutputs = options.Value("download-outputs");
        Require(downloadOutputs == null || (smokeOnly && downloadOutputs is "all" or "toplevel" or "minimal"),
            "--download-outputs requires --smoke-only and all, toplevel or minimal");
        downloadOutputs ??= smokeOnly ? "toplevel" : "all";
        var remoteConnections = options.Positive("remote-connections");
        var locked = options.Flag("locked");
        var profile = options.Flag("profile");
        var paths = options.Paths(2);
        var seed = Resolved(paths[0]);
        var root = paths[1];
        var lockfile = Combine(seed, "MODULE.bazel.lock");
        Require(!locked || File.Exists(lockfile), "--locked requires a seed MODULE.bazel.lock");
        var lockfileMode = locked ? "error" : "off";
        var sdkVersion = Read(Combine(seed, "app-contract.json"))["SdkVersion"]!.ToString();
        var runtimeVersion = expected ?? Runtime(sdkVersion);
        if (stoppedProducerOutputBase != null)
        {
            stoppedProducerOutputBase = Resolved(stoppedProducerOutputBase);
            var output = Combine(seed, "bazel-out");
            Require(new DirectoryInfo(output).LinkTarget != null &&
                Resolved(output).StartsWith(Combine(stoppedProducerOutputBase, "execroot") + "/", StringComparison.Ordinal),
                "Seed bazel-out does not match the requested output base");
            Run(seed, ["--output_base=" + stoppedProducerOutputBase, "--ignore_all_rc_files", "shutdown"], seconds: 120);
        }
        string sdkArchiveSha256 = Digest(SdkArchive(seed));
        Fresh(root);
        var workspace = Combine(root, "workspace");
        CopyWorkspace(seed, workspace, link: true);
        if (locked) File.Copy(lockfile, Combine(workspace, "MODULE.bazel.lock"));
        List<Dictionary<string, object?>> runs = [];
        foreach (var name in new[] { "recover", "body-edit", "api-edit" })
        {
            var edit = name != "recover";
            if (edit)
            {
                string source = name == "body-edit"
                    ? $"System.Console.WriteLine(\"EDITED_SDK_FROM_SOURCE=\"+System.Environment.Version); return System.Environment.Version.ToString()==\"{runtimeVersion}\" ? 0 : 1;"
                    : $"public class Program {{ public static int Main() => Verify(System.Environment.Version); public static int Verify(System.Version version) => version.ToString()==\"{runtimeVersion}\" ? 0 : 1; }}";
                // Replace the hard link rather than modifying the seed.
                var temporary = Combine(workspace, GetRandomFileName());
                File.WriteAllText(temporary, source);
                File.Move(temporary, Combine(workspace, "App.cs"), true);
            }
            var log = Combine(root, name + ".execution.json");
            var trace = Combine(root, name + ".profile.json");
            List<string> command = ["--batch", "--host_jvm_args=-Xmx1024m", "--output_base=" + Combine(root, "base"),
                "--output_user_root=" + Combine(root, "user"), "--ignore_all_rc_files", "test", "//:smoke", "--jobs=1",
                "--lockfile_mode=" + lockfileMode, "--disk_cache=", "--remote_cache=" + cache, "--remote_upload_local_results=false",
                "--remote_cache_async=false", "--remote_download_outputs=" + downloadOutputs, "--test_output=all", "--execution_log_json_file=" + log];
            if (profile) command.AddRange(["--profile=" + trace, "--generate_json_trace_profile", "--noslim_profile", "--experimental_profile_include_target_label"]);
            if (smokeOnly || edit) command.Add("--nocache_test_results");
            if (remoteConnections != null) command.Add("--remote_max_connections=" + remoteConnections);
            var timer = Stopwatch.StartNew();
            var result = Run(workspace, [.. command], Combine(root, name + ".log"), seconds: 3600);
            var elapsed = timer.Elapsed.TotalSeconds;
            Dictionary<string, Input> files = [];
            var rows = Actions(log, files);
            var producers = rows.Where(x => x.mnemonic == "SourceSdkBuild").ToArray();
            var archives = rows.Where(x => x.mnemonic == "SourceSdkArchive").ToArray();
            Require(producers.All(x => x.cacheHit) && archives.All(x => x.cacheHit) &&
                (edit || (producers.Length == 1 && archives.Length == 1)), "Expected a cached SDK producer and archive");
            if (smokeOnly)
            {
                Require(archives[0].sdkDigests is [var digest] && digest == sdkArchiveSha256, "Recovered SDK digest differs");
                Require(rows.All(x => x.mnemonic == "TestRunner" || x.cacheHit) && rows.Any(x => x.mnemonic == "MSBuildGraph"),
                    "Expected cached smoke graph");
                Require(result.Lines.Contains("SDK_FROM_SOURCE=" + runtimeVersion), "Unexpected smoke runtime version");
            }
            else if (edit) Require(rows.Any(x => x.mnemonic == "MSBuildGraph" && !x.cacheHit), "Missing graph rebuild");
            else Require(rows.All(x => x.cacheHit), "Full recovery requires all cache hits");
            if (edit || smokeOnly) Require(rows.Any(x => x.IsTest() && !x.cacheHit), "Expected a fresh test");
            if (downloadOutputs == "all") Require(Digest(SdkArchive(workspace)) == sdkArchiveSha256, "Downloaded SDK digest differs");
            var report = new Dictionary<string, object?>
            {
                ["case"] = name, ["bazelSeconds"] = elapsed, ["wallSeconds"] = timer.Elapsed.TotalSeconds,
                ["actions"] = rows, ["testExecutionSeconds"] = ExecutionSeconds(rows),
                ["runfiles"] = Inventory(Combine(root, name + ".runfiles.json"), files, smokeOnly && profile ? runtimeVersion : null),
            };
            if (profile) report["profile"] = Profile(trace);
            runs.Add(report);
            Write(Combine(root, "report.json"), new { sdkArchiveSha256, sdkVersion, lockfileMode, downloadOutputs, remoteConnections,
                smokeOnly, profile, runtimeVersion, stoppedProducerOutputBase, runs });
            Console.WriteLine($"{name} {report["wallSeconds"]:F2}");
            if (smokeOnly) break;
        }
    }
}
