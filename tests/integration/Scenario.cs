global using System.Security.Cryptography;
global using System.Text.Json;
global using System.Text.Json.Nodes;
global using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Formats.Tar;
using System.Runtime.InteropServices;

internal sealed partial class Scenario
{
    private const string ModuleFile = "MODULE.bazel", BuildFile = "BUILD.bazel", ModuleLock = "MODULE.bazel.lock";
    private const string Contract = "graph.generated.json", GraphDefs = "graph.generated.bzl";
    private const string DirectoryProps = "Directory.Build.props", DirectoryTargets = "Directory.Build.targets";
    private const string GraphWorkspace = "bazel-bin/graph.graph/workspace", GraphReport = "bazel-bin/graph.graph/report.json";
    private const string Sandbox = "--strategy=MSBuildGraph=linux-sandbox";

    private readonly string runfiles = Environment.CurrentDirectory;
    private readonly string Scratch = Directory.CreateTempSubdirectory("msbuild-bazel-integration-").FullName;
    private string Consumer => Path.Combine(Scratch, "consumer");
    private string[]? standalone;
    private string Rules { get; }
    private string IntegrationDir => Path.Combine(runfiles, standalone == null ? "" : "bazel-bin", "tests", "integration");
    private string Temp => Env("TEST_TMPDIR");
    private string Rid => RuntimeInformation.RuntimeIdentifier;
    private string OutputBase { get; set; }

    private Scenario(bool nested)
    {
        OutputBase = Path.Combine(Scratch, "bazel");
        Rules = nested ? Path.Combine(Scratch, "msbuild-bazel") : runfiles;
    }

    private string Env(string name)
    {
        var value = Environment.GetEnvironmentVariable(name) ?? "";
        if (value.Length == 0) return value;
        if (name == "BAZEL_9" || name.EndsWith("_METADATA", StringComparison.Ordinal))
            return string.Join(' ', value.Split(' ').Select(path => Path.GetFullPath(path, runfiles)));
        return name is "RULES_ARCHIVE" or "NATIVE_HELPERS" ? Path.GetFullPath(value, runfiles) : value;
    }

    private static int Main(string[] args)
    {
        if (args is ["launcher-host", ..]) return LauncherHost(args[1..]);
        try
        {
            switch (args)
            {
                case []: RunScenario(); break;
                case ["direct", var name]: RunScenario(name); break;
                case ["fixture", var name, var root, var sync]: PrepareFixture(name, root, sync); break;
                case ["standalone", var name, _, ..]: RunScenario(name, args[2..]); break;
                case ["worker", var root, var variant]: GraphWorker(root, variant); break;
                case ["replay", var workspace, var contract, var report, ..] when args.Length == 4 || args is [_, _, _, _, "--seed"]:
                    ReplayOutputs(workspace, contract, report, args.Length == 5);
                    break;
                default: throw new ArgumentException("Expected worker DIR VARIANT or replay WORKSPACE CONTRACT REPORT [--seed]");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void RunScenario(string? name = null, string[]? startup = null)
    {
        var test = new Scenario(nested: name == null) { standalone = startup };
        try
        {
            if (name != null)
            {
                if (startup == null) test.DirectProbe(name);
                else test.StandaloneGraph(name);
                return;
            }
            // The framework's TEST_TMPDIR can inherit the rules checkout's .editorconfig.
            Copy(test.Env("BIT_WORKSPACE_DIR"), test.Consumer);
            Directory.CreateDirectory(test.Rules);
            TarFile.ExtractToDirectory(test.Env("RULES_ARCHIVE"), test.Rules, false);
            Check(!Directory.EnumerateFileSystemEntries(test.Rules, "*", SearchOption.AllDirectories)
                .Any(p => File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)), "Linked rules archive entry");
            Directory.SetCurrentDirectory(test.Consumer);
            test.Execute(test.Env("SCENARIO"));
        }
        finally
        {
            try { test.Shutdown(); }
            finally
            {
                Directory.SetCurrentDirectory(test.runfiles);
                Delete(test.Scratch);
            }
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }
    private static void Contains(string text, string needle)
    {
        if (!text.Contains(needle)) throw new InvalidDataException($"Missing {needle} in {text}");
    }
    private static string Read(string path) => File.ReadAllText(path);
    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, text);
    }
    private static void Append(string path, string text) => File.AppendAllText(path, text);
    private static void Replace(string path, string oldText, string newText)
    {
        string text = Read(path);
        Contains(text, oldText);
        Write(path, text.Replace(oldText, newText));
    }
    private static void In(string directory, Action body)
    {
        string previous = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(directory);
        try { body(); }
        finally { Directory.SetCurrentDirectory(previous); }
    }
    private static void Copy(string from, string to)
    {
        if (Directory.Exists(from))
        {
            Directory.CreateDirectory(to);
            foreach (string child in Directory.EnumerateFileSystemEntries(from))
                Copy(child, Path.Combine(to, Path.GetFileName(child)));
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(to))!);
        File.Copy(from, to, true);
        File.SetAttributes(to, File.GetAttributes(to) & ~FileAttributes.ReadOnly);
    }

    // Bazel makes its outputs read-only. Never chmod through output symlinks.
    private static void Delete(params string[] paths)
    {
        foreach (string path in paths)
        {
            if (!Directory.Exists(path))
            {
                if (OperatingSystem.IsWindows() && File.Exists(path) && new FileInfo(path).LinkTarget == null)
                    File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                continue;
            }
            if (new DirectoryInfo(path).LinkTarget == null)
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserWrite);
                foreach (string child in Directory.EnumerateFileSystemEntries(path)) Delete(child);
            }
            Directory.Delete(path);
        }
    }

    private static JsonNode Json(string path) => JsonNode.Parse(Read(path))!;
    private static void Save(string path, JsonNode data) => Write(path, data.ToJsonString());
    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    private static IEnumerable<(string, string)> FileHashes(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(p => (Path.GetRelativePath(root, p), Hash(p)));

    private static int FileModeBits(string path) =>
        OperatingSystem.IsWindows() ? (int)File.GetAttributes(path) : (int)File.GetUnixFileMode(path);

    private static JsonObject InventoryFiles(params string[] roots)
    {
        var files = new JsonObject();
        foreach (string root in roots)
            foreach (var (path, hash) in FileHashes(root))
                if (!path.EndsWith(".AssemblyReference.cache", StringComparison.Ordinal))
                    files.Add(path, new JsonObject { ["sha256"] = hash, ["mode"] = FileModeBits(Path.Combine(root, path)) & 511 });
        return files;
    }

    private static string Run(string executable, params string[] args) => Invoke(executable, args);
    private static string RunFails(string executable, params string[] args) => Invoke(executable, args, failure: true);
    private static string Invoke(string executable, string[] args, bool failure = false, bool stdoutOnly = false, int alternateExit = 0)
    {
        var start = new ProcessStartInfo(executable) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        var errors = child.StandardError.ReadToEndAsync();
        var output = child.StandardOutput.ReadToEnd();
        child.WaitForExit();
        var stderr = errors.GetAwaiter().GetResult();
        if ((child.ExitCode != 0 && child.ExitCode != alternateExit) != failure)
            throw new InvalidDataException($"{executable} {Describe(args)} exited {child.ExitCode}\n{stderr}{output}");
        return stdoutOnly ? output : stderr + output;
    }

    private static string Describe(string[] args) => string.Join(' ', args.Select(arg =>
        arg.StartsWith("--remote_cache=", StringComparison.Ordinal) ? "--remote_cache=<redacted>" : arg));

    private string Bazel(params string[] args) => Nested(args);
    private string BazelStdout(params string[] args) => Nested(args, stdoutOnly: true);
    private string Fails(params string[] args) => Nested(args, failure: true);
    private string Nested(string[] args, bool failure = false, bool stdoutOnly = false)
    {
        string[] options = ["--nosystem_rc", "--nohome_rc", "--noworkspace_rc", "--output_base=" + OutputBase, args[0]];
        var cache = Env("RULES_MSBUILD_TEST_REPOSITORY_CACHE");
        if (cache != "" && args[0] is "build" or "test" or "run" or "coverage") options = [.. options, "--repository_cache=" + cache];
        Console.WriteLine($"bazel {Describe(args)}");
        string[] command = standalone ?? [Env("BIT_BAZEL_BINARY")];
        return Invoke(command[0], [.. command[1..], .. options, .. args[1..]], failure, stdoutOnly);
    }
    private void Shutdown()
    {
        if (Directory.Exists(OutputBase) && standalone?.Contains("--batch") != true) Bazel("shutdown");
    }
    // Start the next variant from the authored inputs in the same workspace.
    // Keep the Bazel server, output base and downloaded repositories alive.
    private void RestoreFixture()
    {
        foreach (string item in Directory.GetFileSystemEntries(Consumer))
        {
            var name = Path.GetFileName(item);
            if (name != ModuleLock && !name.StartsWith("bazel-", StringComparison.Ordinal))
                Delete(item);
        }
        Copy(Path.GetFullPath(Env("BIT_WORKSPACE_DIR"), runfiles), Consumer);
    }

    private void Reset()
    {
        Shutdown();
        Delete(OutputBase);
    }
    private string SdkRoot(string repo = "@dotnet")
    {
        string files = repo + "//:files";
        Bazel("build", files);
        string path = BazelStdout("cquery", files, "--output=files").Split('\n', StringSplitOptions.TrimEntries)
            .Single(s => s.EndsWith("/sdk/dotnet") || s.EndsWith("/sdk/dotnet.exe"));
        string full = Path.Combine(BazelStdout("info", "execution_root").Trim(), path);
        // Nested builds replace the execroot external symlink between invocations.
        if (OperatingSystem.IsLinux()) return Path.GetDirectoryName(Run("realpath", full).Trim())!;
        return Path.GetDirectoryName(File.ResolveLinkTarget(full, true)?.FullName ?? full)!;
    }

    private static JsonNode[] Actions(string log)
    {
        var reader = new Utf8JsonReader(File.ReadAllBytes(log), new JsonReaderOptions { AllowMultipleValues = true });
        var actions = new List<JsonNode>();
        while (reader.Read()) actions.Add(JsonNode.Parse(ref reader)!);
        return actions.ToArray();
    }
    private static void RemoteHits(string log, params (string Mnemonic, int Count)[] expected)
    {
        var actions = Actions(log);
        foreach (var (name, count) in expected)
        {
            var found = actions.Where(a => (string?)a["mnemonic"] == name).ToArray();
            Check(found.Length == count && found.All(a => (bool?)a["cacheHit"] == true && (string?)a["runner"] == "remote cache hit"),
                $"Expected {count} remote hits for {name} in {log}");
        }
    }
    private string[] CacheOptions(string url, string row, bool consumer) =>
        ["--disk_cache=", "--remote_cache=" + url, "--remote_cache_async=false", "--remote_download_outputs=all",
         "--execution_log_json_file=" + Path.Combine(Temp, row + ".execution.json"),
         .. consumer ? new[] { "--remote_upload_local_results=false" } : Array.Empty<string>()];

    private string RecoveryEvidence => Env("TEST_UNDECLARED_OUTPUTS_DIR") is { Length: > 0 } output ? output : Temp;

    private void RecoverHttpOutputs(string[] targets, Action<string> seed, Action<string> recover)
    {
        string script = Path.Combine(runfiles, "tests", "graph_build", "private_http_cache.py");
        string cacheDir = Path.Combine(Scratch, "http-cache");
        var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true };
        foreach (var arg in new[] { "-B", script, "serve", "--root", cacheDir, "--port", "0" })
            start.ArgumentList.Add(arg);
        using var cache = Process.Start(start)!;
        try
        {
            string ready = cache.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult() ?? "";
            const string readyPrefix = "Ready: HTTP port ";
            Check(ready.StartsWith(readyPrefix, StringComparison.Ordinal), "HTTP cache failed to start: " + ready);
            string url = "http://127.0.0.1:" + ready[readyPrefix.Length..];
            Reset();
            Bazel(["build", .. targets, .. CacheOptions(url, "http-seed", false), "--noremote_accept_cached"]);
            seed(Path.Combine(Temp, "http-seed.execution.json"));
            Reset();
            OutputBase = Path.Combine(Scratch, "recovery-bazel");
            string metrics = Path.Combine(cacheDir, "metrics.json");
            Write(Path.Combine(cacheDir, "phase"), "consumer\n");
            Check(SpinWait.SpinUntil(() => (string?)Json(metrics)["phase"] == "consumer", TimeSpan.FromSeconds(10)),
                "HTTP cache did not enter read-only mode");
            Bazel(["build", .. targets, .. CacheOptions(url, "http-recovery", true), "--experimental_remote_require_cached"]);

            string trace = Path.Combine(Temp, "http-recovery.execution.json");
            var actions = Actions(trace);
            foreach (var action in actions)
                Check((bool?)action["cacheHit"] == true, "Fresh recovery executed " + action["mnemonic"]);
            Write(Path.Combine(RecoveryEvidence, "http-recovery.actions.json"), JsonSerializer.Serialize(actions.Select(action => new
            {
                mnemonic = (string?)action["mnemonic"],
                target = (string?)action["targetLabel"],
                runner = (string?)action["runner"],
                cacheHit = (bool?)action["cacheHit"],
            })));
            recover(trace);
            Check(SpinWait.SpinUntil(() => (int?)Json(metrics)["requests"]?["consumer|GET|200"] > 0, TimeSpan.FromSeconds(10)),
                "Missing HTTP cache reads");
            var report = Json(metrics);
            var requests = report["requests"]!.AsObject();
            Check(!requests.Any(entry => entry.Key.StartsWith("consumer|PUT|", StringComparison.Ordinal)), "Recovery attempted HTTP cache writes");
            Check((int?)report["reads"]?["consumer|ac"] > 0 && (int?)report["reads"]?["consumer|cas"] > 0,
                "Recovery did not read both action results and content");
            Save(Path.Combine(RecoveryEvidence, "http-metrics.json"), report);
        }
        finally
        {
            if (!cache.HasExited) cache.Kill();
            cache.WaitForExit();
        }
    }
}
