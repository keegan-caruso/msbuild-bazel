global using static SafePaths;
global using static Harness;
global using System.Diagnostics.CodeAnalysis;
global using System.Net;
using System.Security.Cryptography;

internal static partial class Program
{
    const string GraphContract = "graph.generated.json";
    const string Generated = "graph.generated.bzl";
    const string Version = "9.4.0";
    static string Repo => Env("RULES_MSBUILD_TEST_ROOT") ?? Environment.CurrentDirectory;
    static string Upstream => Combine(Repo, "tests/graph_build/upstream");
    static readonly Dictionary<string, (string Usage, Action<ParsedOptions> Run)> Commands = new()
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
            command.Run(new ParsedOptions(args[1..], command.Usage));
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static string Text(this JsonNode obj, string key) => obj[key]?.GetValue<string>() ?? throw new InvalidDataException($"Missing {key}");
    static bool Flag(this JsonNode obj, string key) => obj[key]?.GetValue<bool>() == true;
    static IEnumerable<string> Strings(this JsonNode obj, string key) =>
        obj[key]?.AsArray().Select(x => x!.GetValue<string>()) ?? [];
    static IEnumerable<JsonNode> Variants(JsonNode project) =>
        project["Configurations"] is JsonArray { Count: > 0 } configs ? configs.Cast<JsonNode>() : [project];
    static IEnumerable<(string Project, JsonNode Node)> Nodes(JsonObject contract) =>
        from entry in contract["Projects"]!.AsObject() from node in Variants(entry.Value!) select (entry.Key, node);

    static ProcessStartInfo Start(string root, string program, params string[] arguments) =>
        new(program, arguments) { WorkingDirectory = root, RedirectStandardOutput = true };

    static ProcessStartInfo Bazel(string root, string[] args, string? version = null)
    {
        var info = BazelRunner.Command(Repo, root, args);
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

    static int Run(ProcessStartInfo info, string? log, bool check = true, double? timeout = null) =>
        BazelRunner.StreamLog(info, log, check, timeout);
}
