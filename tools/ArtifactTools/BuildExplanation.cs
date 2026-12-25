using System.CommandLine;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RulesMSBuild.ArtifactTools;

internal sealed record DiagnosticLaunch(string Command, string Target);

internal static class BuildExplanation
{
    private const string Usage = "Usage: bazel run //:explain [-- before.json after.json]";

    private static Argument<string[]> AddLogs(Command command)
    {
        var logs = new Argument<string[]>("logs") { Arity = new ArgumentArity(0, 2), DefaultValueFactory = _ => [] };
        command.Add(logs);
        return logs;
    }

    internal static Command CreateCommand()
    {
        var command = CliHost.CreateCommand("explain", "Compare workspace inputs recorded by Bazel for a build target.");
        var workspace = new Argument<string>("workspace");
        var target = new Argument<string>("target");
        command.Add(workspace);
        command.Add(target);
        var logs = AddLogs(command);
        command.SetAction(parseResult => Execute(parseResult.GetRequiredValue(workspace), parseResult.GetRequiredValue(target),
            parseResult.GetValue(logs) ?? []));
        return command;
    }

    internal static int Run(string root, string target, string[] args)
    {
        var command = CliHost.CreateRoot("Explain Bazel target rebuilds.");
        var logs = AddLogs(command);
        var parsed = command.Parse(args, CliHost.Parser);
        if (parsed.Errors.Count > 0)
        {
            throw new ArgumentException(Usage);
        }
        return Execute(root, target, parsed.GetValue(logs) ?? []);
    }

    private static int Execute(string root, string target, string[] logs)
    {
        if (logs.Length == 2)
        {
            var baseline = new Dictionary<string, Dictionary<string, string>>();
            Compare(Path.GetFullPath(logs[0], root), baseline, false);
            Compare(Path.GetFullPath(logs[1], root), baseline, true);
            return 0;
        }
        if (logs.Length != 0)
        {
            throw new ArgumentException(Usage);
        }
        var cache = Environment.GetEnvironmentVariable("RULES_MSBUILD_EXPLAIN_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rules_msbuild", "explain");
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root + "\n" + target)));
        var state = Path.Combine(cache, id + ".json");
        var temporary = Directory.CreateTempSubdirectory("msbuild-explain-");
        try
        {
            var log = Path.Combine(temporary.FullName, "execution.json");
            var command = new ProcessStartInfo(Environment.GetEnvironmentVariable("RULES_MSBUILD_BAZEL") ?? "bazel")
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                ArgumentList = { "build", target, "--execution_log_json_file=" + log },
            };
            using var process = Process.Start(command)!;
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                return process.ExitCode;
            }
            var history = File.Exists(state)
                ? JsonSerializer.Deserialize(File.ReadAllText(state), ArtifactJson.Default.ExplainHistory)!
                : new Dictionary<string, Dictionary<string, string>>();
            if (Compare(log, history, true))
            {
                Directory.CreateDirectory(cache);
                var pending = state + "." + Guid.NewGuid();
                File.WriteAllText(pending, JsonSerializer.Serialize(history, ArtifactJson.Default.ExplainHistory));
                File.Move(pending, state, true);
            }
            return 0;
        }
        finally
        {
            temporary.Delete(true);
        }
    }

    private static IEnumerable<JsonDocument> ReadJsonStream(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var offset = 0;
        while (offset < bytes.Length)
        {
            while (offset < bytes.Length && bytes[offset] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                offset++;
            }
            if (offset >= bytes.Length)
            {
                break;
            }
            var reader = new Utf8JsonReader(bytes.AsSpan(offset), isFinalBlock: true, state: default);
            var doc = JsonDocument.ParseValue(ref reader);
            offset += (int)reader.BytesConsumed;
            yield return doc;
        }
    }


    private static bool Compare(string path, Dictionary<string, Dictionary<string, string>> history, bool report)
    {
        var recorded = false;
        foreach (var doc in ReadJsonStream(path))
        {
            using (doc)
            {
                var action = doc.RootElement;
                recorded = true;
                var outputs = action.GetProperty("listedOutputs");
                var name = $"{action.GetProperty("mnemonic")} {action.GetProperty("targetLabel")}";
                var key = name + "\n" + (outputs.GetArrayLength() == 0 ? "" : outputs[0].GetString());
                var inputs = new Dictionary<string, string>();
                foreach (var input in action.GetProperty("inputs").EnumerateArray())
                {
                    var file = input.GetProperty("path").GetString()!;
                    if (!Path.IsPathRooted(file) && !file.StartsWith("external/", StringComparison.Ordinal)
                        && !file.StartsWith("bazel-out/", StringComparison.Ordinal) && !file.StartsWith("../", StringComparison.Ordinal)
                        && input.TryGetProperty("digest", out var digest) && digest.TryGetProperty("hash", out var hash))
                    {
                        inputs[file] = hash.GetString()!;
                    }
                }
                history.TryGetValue(key, out var previous);
                history[key] = inputs;
                if (!report)
                {
                    continue;
                }
                var result = action.GetProperty("cacheHit").GetBoolean() ? "cache hit" : "executed";
                Console.WriteLine($"{name}  {result} ({action.GetProperty("runner")})");
                if (previous is null)
                {
                    Console.WriteLine("  No previous observation for this action.");
                    continue;
                }
                var changes = inputs.Keys.Union(previous.Keys).Order(StringComparer.Ordinal)
                    .Where(file => inputs.GetValueOrDefault(file) != previous.GetValueOrDefault(file)).ToList();
                foreach (var file in changes.Take(20))
                {
                    var kind = !previous.ContainsKey(file) ? "added" : !inputs.ContainsKey(file) ? "removed" : "changed";
                    Console.WriteLine($"  {kind} {file}");
                }
                if (changes.Count > 20)
                {
                    Console.WriteLine($"  and {changes.Count - 20} more");
                }
                if (changes.Count == 0 && result == "executed")
                {
                    Console.WriteLine("  No workspace input changes observed. Check generated inputs, tools, flags and cache availability.");
                }
            }
        }
        if (report && !recorded)
        {
            Console.WriteLine("No recorded actions. Bazel may already have up-to-date outputs.");
        }
        return recorded;
    }
}
