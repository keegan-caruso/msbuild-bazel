global using System.Diagnostics;
global using System.Diagnostics.CodeAnalysis;
global using System.Net;
global using System.Text.Json;
global using System.Text.Json.Nodes;
global using static System.IO.Path;
using System.Security.Cryptography;

internal static partial class Program
{
    const string GraphContract = "graph.generated.json";
    const string Generated = "graph.generated.bzl";
    const string Version = "9.4.0";
    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } s ? s : null;
    static string Repo => Env("RULES_MSBUILD_TEST_ROOT") ?? Environment.CurrentDirectory;
    static string Upstream => Combine(Repo, "tests/graph_build/upstream");
    static readonly Dictionary<string, (string Usage, Action<Options> Run)> Commands = new()
    {
        ["product-recovery"] = ("close|close-sync|seed|check WORKSPACE OUTPUT [--preparation-base BASE] [--seed FILE --actions FILE]", ProductRecovery),
        ["source-trials"] = ("RULES WORKSPACE OUTPUT_BASE RESULTS --qualification-mappings FILE --expected-mappings-sha256 SHA256 --oracle FILE --revision REV", SourceTrials),
        ["full-source"] = ("SOURCE_ARCHIVE WORKSPACE RESULTS [--inventory-only] [--prepare-only] [--bootstrap-unused-locks]", FullSource),
        ["qualify"] = ("WORKSPACE RESULTS --output-base BASE [--versions 9.4.0]", Qualify),
        ["complete-remote"] = ("WORKSPACE RESULTS --output-base BASE --cache-url URL --phase producer|consumer [--seed-evidence FILE] [--edits] [--diagnostics] [--trim-between-rows] [--host-space-path PATH]", CompleteRemote),
        ["benchmark"] = ("WORKSPACE RESULTS --output-base BASE [--samples N] [--cold-build] [--memory-gib N] [--body-only] [--slice NAME] [--continue-api-from RESULTS] [--qualified-raw-results RESULTS] [--edit-case FILE] [--reference-bindings FILE] [--failure-recovery] [--diagnostics] [--diagnostics-only] [--trim-between-rows] [--host-space-path PATH]", Benchmark),
        ["suite"] = ("WORKSPACE VSTEST [--slice NAME]", Suite),
        ["prepare"] = ("SOURCE_ARCHIVE PACKAGE_FEED OUTPUT [--entry PROJECT] [--slice NAME] [--also-slice NAME] [--framework TFM] [--prepared-restore] [--reference-bindings FILE] [--resolve-references]", Prepare),
        ["reference-bindings"] = ("CONTRACT INVENTORY OUTPUT", ReferenceBindings),
        ["http-recovery"] = ("WORKSPACE DIRECTORY --rules CHECKOUT --expected-revision SHA --bazel BAZEL [--repository-cache PATH] [--distdir PATH] [--phase-timeout SECONDS]", HttpRecovery),
        ["self-test"] = ("", SelfTest),
    };

    static int Main(string[] args)
    {
        if (args is [Guard.ExecCommand, .. var arguments]) return Guard.Exec(arguments);
        if (args.Length == 0 || !Commands.TryGetValue(args[0], out var command) || args.Contains("--help"))
        {
            foreach (var (name, item) in Commands)
                Console.WriteLine($"Qualification {name} {item.Usage}");
            return args.Contains("--help") ? 0 : 2;
        }
        try
        {
            command.Run(new Options(args[1..], command.Usage));
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    sealed class Options
    {
        readonly Dictionary<string, List<string>> flags = [];
        readonly List<string> positional = [];
        public Options(string[] args, string usage)
        {
            for (int i = 0; i < args.Length; ++i)
            {
                if (!args[i].StartsWith("--")) { positional.Add(args[i]); continue; }
                var split = args[i].Split('=', 2);
                var key = split[0];
                Require(usage.Split(' ', '[', ']').Contains(key), $"Unknown option {key}");
                if (!flags.TryGetValue(key, out var values)) flags.Add(key, values = []);
                if (usage.Contains(key + "]"))
                {
                    Require(split.Length == 1, "Unexpected flag value: " + key);
                    values.Add("true");
                }
                else values.Add(split.Length == 2 ? split[1] : args[++i]);
            }
        }

        public string[] Arguments(int count)
        {
            Require(positional.Count == count, $"Expected {count} positional arguments");
            return positional.ToArray();
        }
        public string? Get(string key) => flags.GetValueOrDefault(key)?.Single();
        public List<string> Many(string key) => flags.GetValueOrDefault(key) ?? [];
        public string this[string key] => Get(key) ?? throw new ArgumentException($"Missing {key}");
        public bool Has(string key) => flags.ContainsKey(key);
    }

    static void Require([DoesNotReturnIf(false)] bool ok, string error)
    {
        if (!ok) throw new InvalidDataException(error);
    }

    // Resolve existing ancestors even when the requested output does not yet exist.
    static string Absolute(string path)
    {
        var full = GetFullPath(path);
        var current = GetPathRoot(full)!;
        foreach (var component in full[current.Length..].Split(DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Combine(current, component);
            if (Directory.Exists(current))
                current = Directory.ResolveLinkTarget(current, true)?.FullName ?? current;
            else if (File.Exists(current))
                current = File.ResolveLinkTarget(current, true)?.FullName ?? current;
        }
        return current;
    }
    static bool Within(string root, string path) => path == root || path.StartsWith(root + DirectorySeparatorChar, StringComparison.Ordinal);
    static void Fresh(string path) => Require(!Path.Exists(path) && new FileInfo(path).LinkTarget == null, $"Use a fresh path: {path}");
    static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }


    static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };
    static void Write(string path, object data) => File.WriteAllText(path, JsonSerializer.Serialize(data, Pretty) + "\n");
    static string Text(this JsonNode obj, string key) => obj[key]?.GetValue<string>() ?? throw new InvalidDataException($"Missing {key}");
    static bool Flag(this JsonNode obj, string key) => obj[key]?.GetValue<bool>() == true;
    static IEnumerable<string> Strings(this JsonNode obj, string key) =>
        obj[key]?.AsArray().Select(x => x!.GetValue<string>()) ?? [];
    static IEnumerable<JsonNode> Variants(JsonNode project) =>
        project["Configurations"] is JsonArray { Count: > 0 } configs ? configs.Cast<JsonNode>() : [project];
    static IEnumerable<(string Project, JsonNode Node)> Nodes(JsonObject contract) =>
        from entry in contract["Projects"]!.AsObject() from node in Variants(entry.Value!) select (entry.Key, node);

    static ProcessStartInfo Start(string root, string program, params string[] arguments)
    {
        var info = new ProcessStartInfo(program) { WorkingDirectory = root, RedirectStandardOutput = true };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        return info;
    }

    static ProcessStartInfo Bazel(string root, string[] args, string? version = null)
    {
        var info = RecoveryTools.Bazel(Repo, root, args);
        info.RedirectStandardOutput = true;
        if (version != null) info.Environment["USE_BAZEL_VERSION"] = version;
        return info;
    }

    static string Output(ProcessStartInfo info)
    {
        using var process = Process.Start(info)!;
        var result = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Require(process.ExitCode == 0, $"{info.FileName} exited with {process.ExitCode}");
        return result;
    }

    static int Run(ProcessStartInfo info, string? log, bool check = true, double? timeout = null)
    {
        info.RedirectStandardError = true;
        using var file = log == null ? null : File.CreateText(log);
        var writer = TextWriter.Synchronized(file ?? TextWriter.Null);
        using var process = Process.Start(info)!;
        process.OutputDataReceived += (_, e) => { if (e.Data != null) writer.WriteLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) writer.WriteLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (timeout.HasValue && !process.WaitForExit(TimeSpan.FromSeconds(timeout.Value)))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new TimeoutException(log);
        }
        process.WaitForExit();
        Require(!check || process.ExitCode == 0, $"{info.FileName} exited with {process.ExitCode}, see {log}");
        return process.ExitCode;
    }
}
