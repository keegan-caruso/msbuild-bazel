global using System.Security.Cryptography;
global using System.Text.Json;
global using System.Text.Json.Nodes;
global using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

internal sealed partial class Scenario
{
    private const string ModuleFile = "MODULE.bazel", BuildFile = "BUILD.bazel", ModuleLock = "MODULE.bazel.lock";
    private const string Contract = "graph.generated.json", GraphDefs = "graph.generated.bzl";
    private const string DirectoryProps = "Directory.Build.props", DirectoryTargets = "Directory.Build.targets";
    private const string GraphWorkspace = "bazel-bin/graph.graph/workspace", GraphReport = "bazel-bin/graph.graph/report.json";
    private const string Sandbox = "--strategy=MSBuildGraph=linux-sandbox";

    private readonly string runfiles = Environment.CurrentDirectory;
    private readonly string temporary = Directory.CreateTempSubdirectory("msbuild-bazel-integration-").FullName;
    private string Scratch { get; set; }
    private string Consumer => Path.Combine(temporary, "consumer");
    private string[]? standalone;
    private string Rules { get; }
    private string IntegrationDir => Path.Combine(runfiles, standalone == null ? "" : "bazel-bin", "tests", "integration");
    private string Temp => Env("TEST_TMPDIR");
    private string Rid => RuntimeInformation.RuntimeIdentifier;
    private string OutputBase { get; set; }

    private Scenario(bool nested)
    {
        Scratch = temporary;
        OutputBase = Path.Combine(temporary, "bazel");
        Rules = nested ? Path.Combine(temporary, "msbuild-bazel") : runfiles;
    }

    private static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "";

    private static int Main(string[] args)
    {
        if (args is ["--pty", var device, var log, _, ..]) return PseudoTerminal.Exec(device, log, args[3..]);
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
            // Resolve each declared rootpath while still in the runfiles directory.
            foreach (var key in Env("ENV_VARS_TO_ABSOLUTIFY").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                Environment.SetEnvironmentVariable(key, Path.GetFullPath(Env(key)));
            // The framework's TEST_TMPDIR can inherit the rules checkout's .editorconfig.
            test.CopyFixture();
            Directory.CreateDirectory(test.Rules);
            TarFile.ExtractToDirectory(Env("RULES_ARCHIVE"), test.Rules, false);
            Check(!Directory.EnumerateFileSystemEntries(test.Rules, "*", SearchOption.AllDirectories)
                .Any(p => File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)), "Linked rules archive entry");
            Directory.SetCurrentDirectory(test.Consumer);
            test.RunCases(Env("SCENARIO").Split(' '));
        }
        finally
        {
            try { test.Shutdown(); }
            finally
            {
                Directory.SetCurrentDirectory(test.runfiles);
                Delete(test.temporary);
            }
        }
    }

    private void RunCases(string[] cases)
    {
        if (cases.Length == 1)
        {
            Execute(cases[0]);
            return;
        }

        // Keep the nested server and its action cache, never a previous case's sources.
        List<Exception> failures = [];
        for (int i = 0; i < cases.Length; ++i)
        {
            if (i != 0) RestoreFixture();
            Scratch = Directory.CreateDirectory(Path.Combine(temporary, $"case-{i}")).FullName;
            Console.WriteLine($"Running {cases[i]}");
            try
            {
                Execute(cases[i]);
                Console.WriteLine($"PASS {cases[i]}");
            }
            catch (Exception error)
            {
                failures.Add(new InvalidOperationException($"Failed //tests/integration:{cases[i]}", error));
            }
        }
        if (failures.Count != 0) throw new AggregateException(failures);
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

    private const string Exe = "<OutputType>Exe</OutputType>";
    private static string SdkProject(string properties = "", string items = "") =>
        $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>{properties}</PropertyGroup>{items}</Project>""";

    private static void WriteProject(string path, string properties = "", string items = "") =>
        Write(path, SdkProject(properties, items));

    private static void AssertTreeParity(string root, IEnumerable<(string, string)> before, string message) =>
        Check(before.SequenceEqual(FileHashes(root)), message);

    private static IEnumerable<(string, string)> FileHashes(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(p => (Path.GetRelativePath(root, p), Hash(p)));

    private enum TreeComparison { Content, BuildProducts, Exact }

    private static void AssertTreeParity(string actual, string control, TreeComparison comparison = TreeComparison.Content)
    {
        if (comparison == TreeComparison.Content)
        {
            var files = FileHashes(actual).ToArray();
            Check(files.Length > 0 && files.SequenceEqual(FileHashes(control)), $"{actual} disagrees with {control}");
            return;
        }

        bool exact = comparison == TreeComparison.Exact;
        var outputs = InventoryFiles(exact, actual);
        var baseline = InventoryFiles(exact, control);
        var differences = outputs.Select(file => file.Key).Union(baseline.Select(file => file.Key))
            .Where(path => !JsonNode.DeepEquals(outputs[path], baseline[path])).ToArray();
        Check(outputs.Count > 0 && differences.Length == 0, $"{actual} differs from {control}: {string.Join(", ", differences)}");
    }

    // Keep Starlark expressions (glob, deps variables) in the fixtures, and
    // generate the repeated project paths and target declarations here.
    private sealed class BuildFileBuilder
    {
        private readonly List<string> lines = [];

        public void Add(string line) => lines.Add(line);
        public void Load(params string[] symbols) =>
            Add($"load(\"@rules_msbuild//msbuild:defs.bzl\", {string.Join(", ", symbols.Select(s => $"\"msbuild_{s}\""))})");

        public void Rule(string rule, string name, string attributes) =>
            Add($"""msbuild_{rule}(name = "{name}", {attributes})""");

        public void Launcher(string name, string project = AppProject, bool test = false, string? runtime = null)
        {
            string host = runtime == null ? "" : $", runtime_host = \"@{runtime}//:runtime\"";
            Rule(test ? "graph_test" : "graph_binary", name, $"""graph = ":graph", project = "{project}"{host}""");
        }

        public static void AppendApp(string project, string? test = null, string? testProject = null, bool load = true)
        {
            var build = new BuildFileBuilder();
            build.Add("""load(":graph.generated.bzl", "app_graph")""");
            if (load) build.Load(test == null ? ["graph_binary"] : ["graph_binary", "graph_test"]);
            build.Add(AppGraph + ")");
            build.Launcher("app", project);
            if (test != null) build.Launcher(test, testProject ?? project, test: true);
            Append(BuildFile, "\n" + build);
        }

        public void Group(string name, string project, string attributes = "", string? other = null)
        {
            string[] names = other == null ? [project] : [project, other];
            string projects = JsonSerializer.Serialize(names.Select(n => $"{n}/{n}.csproj"));
            string inputs = JsonSerializer.Serialize(names.Select(n => $"{n}/*"));
            Rule("project_group", name, $"""projects = {projects}, framework = "net11.0", srcs = glob({inputs}), {attributes}""");
        }

        public string DiamondGroups(DiamondVariant variant = DiamondVariant.Standard, bool imports = false)
        {
            const string common = """shared_srcs = ["Directory.Build.props"], """;
            const string shared = """shared_srcs = ["Common/Shared.cs"], """;
            string? other = variant switch { DiamondVariant.TwoApps => "App2", DiamondVariant.MixedOutputs => "Extra", _ => null };
            string props = imports ? common : "";
            string source = variant == DiamondVariant.SharedSource ? shared : "";
            if (imports) Add("""LEFT_DEPS = [":leaf"]""");
            Group("leaf", "Leaf", props + source);
            Group("left", "Left", props + (imports ? "deps = LEFT_DEPS" : """deps = [":leaf"]"""));
            Group("right", "Right", props + """deps = [":leaf"]""");
            string appImports = imports ? """shared_srcs = ["Directory.Build.props", "GroupRefs.props"], """ : source;
            string apps = variant == DiamondVariant.TwoApps ? """["App/App.csproj", "App2/App2.csproj"]""" : """["App/App.csproj"]""";
            Group("app", "App", appImports + $"""deps = [":left", ":right"], executable_projects = {apps},""", other);
            return apps;
        }

        public override string ToString() => string.Join('\n', lines) + "\n";
    }

    private static class ModuleBuilder
    {
        public static void IncludeSdk(string module, string template)
        {
            // Keep the fixture's module name and additional repository declarations.
            var parts = Read(module).Split('\n', 2);
            Write(module, parts[0] + "\n" + Read(template).Split('\n', 2)[1] + parts[1]);
        }

        public static string Register(string kind, string name, string attributes, string metadata, string? platform = null)
        {
            string platforms = platform == null ? "" : $"platforms=[\"{platform}\"],";
            return $"dotnet.{kind}(name=\"{name}\",{attributes},{platforms}metadata_urls=[\"{SdkUri(metadata)}\"])\nuse_repo(dotnet,\"{name}\")\n";
        }
    }

    private static JsonObject SyntheticRelease(string kind, string version, JsonArray files, string? runtime = null)
    {
        var product = new JsonObject { ["version"] = version, ["files"] = files };
        if (runtime != null) product["runtime-version"] = runtime;
        return new JsonObject { [kind] = product };
    }

    private static JsonObject ReleaseFile(string rid, string name, string url, string hash) =>
        new() { ["rid"] = rid, ["name"] = name, ["url"] = url, ["hash"] = hash };

    private static JsonObject ReleaseMetadata(JsonObject release) => new() { ["releases"] = new JsonArray(release) };

    private static void WriteTarGz(string path, TarEntryFormat format, IEnumerable<(string Name, string Text, bool Executable)> files)
    {
        using var gzip = new GZipStream(File.Create(path), CompressionMode.Compress);
        using var writer = new TarWriter(gzip, format);
        foreach (var (name, text, executable) in files)
        {
            TarEntry entry = format == TarEntryFormat.Gnu
                ? new GnuTarEntry(TarEntryType.RegularFile, name) { ModificationTime = DateTimeOffset.UnixEpoch }
                : new PaxTarEntry(TarEntryType.RegularFile, name);
            entry.Mode = (UnixFileMode)(executable ? 493 : 420); // 0755 or 0644
            using var data = new MemoryStream(Encoding.UTF8.GetBytes(text));
            entry.DataStream = data;
            writer.WriteEntry(entry);
        }
    }

    private static void WriteZip(string path, ZipArchiveMode mode, params (string Name, string Text)[] files)
    {
        using var zip = ZipFile.Open(path, mode);
        foreach (var (name, text) in files)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(text);
        }
    }

    private static string NugetArchive(string label, string package, string version, string path, string suffix = "", bool local = false)
    {
        string content = Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(path)));
        string archive = local ? Path.GetFileName(path) : path;
        return $"""msbuild_nuget_package(name="{label}",package_id="{package}",version="{version}",archive="{archive}",archive_sha256="{Hash(path)}",content_hash="{content}"{suffix})""";
    }

    private void PackPackage(string package, string version, string feed, string code, string items = "", string? host = null)
    {
        string root = Path.Combine(Scratch, package + "-" + version);
        string project = Path.Combine(root, package + ".csproj");
        WriteProject(project, $"<Version>{version}</Version>", items);
        Write(Path.Combine(root, "Code.cs"), code);
        Run(host ?? HostDotnet, "pack", project, "-o", feed, "-p:UseSharedCompilation=false", "-p:RestoreSources=" + feed, "-p:NuGetAudit=false");
    }

    private void PackGroupPackage(string package, string version, string feed, int value)
    {
        PackPackage(package, version, feed, $"public static class Number {{ public static int Value() => {value}; }}");
        string file = $"{package}.{version}.nupkg";
        Copy(Path.Combine(feed, file), $"packages/{file}");
    }

    private string RestoreLockFiles(string variant, string feed, string[] projects, params string[] shared)
    {
        string workspace = Path.Combine(Scratch, "restore-" + variant);
        foreach (string path in projects.Concat(shared).Append("global.json"))
            Copy(path, Path.Combine(workspace, path));
        In(workspace, () => Run(HostDotnet, "restore", projects[0], "--use-lock-file", "--source", feed,
            "--packages", Path.Combine(workspace, ".nuget"), "-p:Configuration=Release", "-p:NuGetAudit=false"));
        foreach (string project in projects)
        {
            string path = Path.Combine(Path.GetDirectoryName(project)!, "packages.lock.json");
            Copy(Path.Combine(workspace, path), path);
        }
        return workspace;
    }

    private static int FileModeBits(string path) =>
        OperatingSystem.IsWindows() ? (int)File.GetAttributes(path) : (int)File.GetUnixFileMode(path);

    private static JsonObject InventoryFiles(params string[] roots) => InventoryFiles(false, roots);

    private static JsonObject InventoryFiles(bool exact, params string[] roots)
    {
        var files = new JsonObject();
        foreach (string root in roots)
            foreach (var (path, hash) in FileHashes(root))
                if (exact || !path.EndsWith(".AssemblyReference.cache", StringComparison.Ordinal))
                    files.Add(path, new JsonObject { ["sha256"] = hash, ["mode"] = FileModeBits(Path.Combine(root, path)) & (exact ? -1 : 511) });
        return files;
    }

    private static string Run(string executable, params string[] args) => Invoke(executable, args);
    private static string RunFails(string executable, params string[] args) => Invoke(executable, args, failure: true);
    private static string Invoke(string executable, string[] args, bool failure = false, bool stdoutOnly = false, int alternateExit = 0)
    {
        var result = Process.RunAndCaptureText(executable, args);
        int code = result.ExitStatus.ExitCode;
        if ((code != 0 && code != alternateExit) != failure)
            throw new InvalidDataException($"{executable} {Describe(args)} exited {code}\n{result.StandardError}{result.StandardOutput}");
        return stdoutOnly ? result.StandardOutput : result.StandardError + result.StandardOutput;
    }

    private static string Describe(string[] args) => string.Join(' ', args.Select(arg =>
        arg.StartsWith("--remote_cache=", StringComparison.Ordinal) ? "--remote_cache=<redacted>" : arg));

    // Split graphs publish the compatibility tree only when explicitly requested.
    private void BuildGraphWorkspace() => Bazel("build", "//:graph", "--output_groups=workspace,diagnostics");

    // Startup flags preclude --version. Bazelisk can print its own version before Bazel's.
    private string BazelVersion() => BazelStdout("version", "--gnu_format").Split('\n', StringSplitOptions.TrimEntries)
        .Single(line => line.StartsWith("bazel ", StringComparison.Ordinal));

    private string Bazel(params string[] args) => Nested(args);
    private string BazelStdout(params string[] args) => Nested(args, stdoutOnly: true);
    private string Fails(params string[] args) => Nested(args, failure: true);
    private string Nested(string[] args, bool failure = false, bool stdoutOnly = false)
    {
        string[] options = ["--output_base=" + OutputBase, args[0]];
        var cache = Env("RULES_MSBUILD_TEST_REPOSITORY_CACHE");
        if (cache != "" && args[0] is "build" or "test" or "run" or "coverage") options = [.. options, "--repository_cache=" + cache];
        Console.WriteLine($"bazel {Describe(args)}");
        string[] command = standalone == null ? [Env("BIT_BAZEL_BINARY")] : [.. standalone, "--ignore_all_rc_files"];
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
        ClearFixture();
        CopyFixture();
    }

    private void ClearFixture(bool keepModule = false)
    {
        foreach (string item in Directory.GetFileSystemEntries(Consumer))
        {
            var name = Path.GetFileName(item);
            if (keepModule && name is ModuleFile or "global.json") continue;
            if (name != ModuleLock && !name.StartsWith("bazel-", StringComparison.Ordinal))
                Delete(item);
        }
    }

    private void CopyFixture()
    {
        Copy(Path.GetFullPath(Env("BIT_WORKSPACE_DIR"), runfiles), Consumer);
        if (Env("FIXTURE_INPUTS") is not { Length: > 0 } inputs) return;
        foreach (var (path, file) in JsonSerializer.Deserialize<Dictionary<string, string>>(inputs)!)
        {
            string shared = Path.Combine(IntegrationDir, "fixtures", file), destination = Path.Combine(Consumer, path);
            if (path == ModuleFile)
                ModuleBuilder.IncludeSdk(destination, shared);
            else if (path == "global.json" && File.Exists(destination))
            {
                var global = Json(shared);
                global["msbuild-sdks"] = Json(destination)["msbuild-sdks"]!.DeepClone();
                Write(destination, global.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            }
            else Copy(shared, destination);
        }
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
    private sealed class ExecutionTrace(string log, string output = "")
    {
        public string Output { get; } = output;
        public JsonNode[] Rows { get; } = Actions(log);
        public IEnumerable<JsonNode> For(string name) => Rows.Where(a => (string?)a["mnemonic"] == name);
        public IEnumerable<JsonNode> Executed(string name) => For(name).Where(a => (bool?)a["cacheHit"] != true);

        public IEnumerable<string> ExecutedTargets(string name) =>
            Executed(name).Select(action => action["targetLabel"]!.ToString().Split(':').Last());

        public void Expect(params (string Mnemonic, int Count)[] expected)
        {
            foreach (var (name, count) in expected)
            {
                int actual = For(name).Count();
                Check(actual == count, $"Expected {count} {name} actions, got {actual} in {log}");
            }
        }

        public void RemoteHits(params (string Mnemonic, int Count)[] expected)
        {
            Expect(expected);
            foreach (var (name, _) in expected)
                Check(For(name).All(a => (bool?)a["cacheHit"] == true && (string?)a["runner"] == "remote cache hit"),
                    $"Expected remote hits for {name} in {log}");
        }
    }

    private ExecutionTrace Trace(string path, params string[] args) =>
        new(path, Bazel([args[0], "--execution_log_json_file=" + path, .. args[1..]]));

    private static string[] CacheFlags(string url = "") => url.Length == 0
        ? ["--disk_cache=", "--remote_cache="]
        : ["--disk_cache=", "--remote_cache=" + url, "--remote_cache_async=false", "--remote_download_outputs=all"];

    private string[] CacheOptions(string url, string row, bool consumer) =>
        [.. CacheFlags(url), "--execution_log_json_file=" + Path.Combine(Temp, row + ".execution.json"),
         .. consumer ? new[] { "--remote_upload_local_results=false" } : Array.Empty<string>()];

    private string RecoveryEvidence => Env("TEST_UNDECLARED_OUTPUTS_DIR") is { Length: > 0 } output ? output : Temp;

    private void RecoverHttpOutputs(string[] targets, Action<ExecutionTrace> seed, Action<ExecutionTrace> recover)
    {
        using var cache = CacheServer.Local(Path.Combine(Scratch, "http-cache"), 1L << 30);
        string url = cache.Url;
        Reset();
        Bazel(["build", .. targets, .. CacheOptions(url, "http-seed", false), "--noremote_accept_cached"]);
        seed(new ExecutionTrace(Path.Combine(Temp, "http-seed.execution.json")));
        Reset();
        OutputBase = Path.Combine(Scratch, "recovery-bazel");
        cache.Phase = "consumer";
        Bazel(["build", .. targets, .. CacheOptions(url, "http-recovery", true), "--experimental_remote_require_cached"]);

        var trace = new ExecutionTrace(Path.Combine(Temp, "http-recovery.execution.json"));
        var actions = trace.Rows;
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
        var report = cache.Metrics();
        var requests = report["requests"]!.AsObject();
        Check(!requests.Any(entry => entry.Key.StartsWith("consumer|PUT|", StringComparison.Ordinal)), "Recovery attempted HTTP cache writes");
        Check((int?)report["reads"]?["consumer|ac"] > 0 && (int?)report["reads"]?["consumer|cas"] > 0,
            "Recovery did not read both action results and content");
        Save(Path.Combine(RecoveryEvidence, "http-metrics.json"), report);
    }
}
