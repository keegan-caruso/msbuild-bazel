using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RulesMSBuild.ArtifactTools;

internal sealed record DiagnosticLaunch(string Command, string Target);

internal static class BuildExplanation
{
    internal static Command CreateCommand(bool profile)
    {
        var command = CliHost.CreateCommand(
            profile ? "profile" : "explain",
            profile ? "Summarize recorded Bazel actions and timings for a build target." : "Compare workspace inputs recorded by Bazel for a build target.");
        var workspace = new Argument<string>("workspace");
        var target = new Argument<string>("target");
        command.Add(workspace);
        command.Add(target);
        if (profile)
        {
            var log = new Argument<string?>("execution-log") { DefaultValueFactory = _ => null };
            command.Add(log);
            command.SetAction(parseResult => Execute(parseResult.GetRequiredValue(workspace), parseResult.GetRequiredValue(target),
                parseResult.GetValue(log) is { } path ? [path] : [], profile: true));
        }
        else
        {
            var logs = new Argument<string[]>("logs") { Arity = new ArgumentArity(0, 2), DefaultValueFactory = _ => [] };
            command.Add(logs);
            command.SetAction(parseResult => Execute(parseResult.GetRequiredValue(workspace), parseResult.GetRequiredValue(target),
                parseResult.GetValue(logs) ?? [], profile: false));
        }
        return command;
    }

    internal static int Run(string root, string target, string[] args, bool profile)
    {
        var command = CliHost.CreateRoot(profile ? "Profile Bazel target actions." : "Explain Bazel target rebuilds.");
        if (profile)
        {
            var log = new Argument<string?>("execution-log") { DefaultValueFactory = _ => null };
            command.Add(log);
            var parsed = command.Parse(args, CliHost.Parser);
            if (parsed.Errors.Count > 0)
            {
                throw new ArgumentException("Usage: bazel run //:profile [-- execution.json]");
            }
            return Execute(root, target, parsed.GetValue(log) is { } path ? [path] : [], profile: true);
        }
        var logs = new Argument<string[]>("logs") { Arity = new ArgumentArity(0, 2), DefaultValueFactory = _ => [] };
        command.Add(logs);
        var explainParsed = command.Parse(args, CliHost.Parser);
        if (explainParsed.Errors.Count > 0)
        {
            throw new ArgumentException("Usage: bazel run //:explain [-- before.json after.json]");
        }
        return Execute(root, target, explainParsed.GetValue(logs) ?? [], profile: false);
    }

    private static int Execute(string root, string target, string[] logs, bool profile)
    {
        if (profile && logs.Length == 1)
        {
            Profile(Path.GetFullPath(logs[0], root));
            return 0;
        }
        if (!profile && logs.Length == 2)
        {
            var baseline = new Dictionary<string, Dictionary<string, string>>();
            Compare(Path.GetFullPath(logs[0], root), baseline, false);
            Compare(Path.GetFullPath(logs[1], root), baseline, true);
            return 0;
        }
        if (logs.Length != 0)
        {
            throw new ArgumentException(profile
                ? "Usage: bazel run //:profile [-- execution.json]"
                : "Usage: bazel run //:explain [-- before.json after.json]");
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
            var start = Stopwatch.GetTimestamp();
            using var process = Process.Start(command)!;
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                return process.ExitCode;
            }
            if (profile)
            {
                Console.WriteLine(FormattableString.Invariant($"Build elapsed {Stopwatch.GetElapsedTime(start).TotalSeconds:F3}s"));
                Profile(log);
                return 0;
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

    private static void Profile(string path)
    {
        var rows = new Dictionary<(string Action, string Runner, bool Hit), (int Count, decimal Seconds, int Missing)>();
        foreach (var doc in ReadJsonStream(path))
        {
            using (doc)
            {
                var action = doc.RootElement;
                var key = (action.GetProperty("mnemonic").GetString()!, action.GetProperty("runner").GetString()!,
                    action.GetProperty("cacheHit").GetBoolean());
                var row = rows.GetValueOrDefault(key);
                row.Count++;
                if (action.TryGetProperty("metrics", out var metrics) && metrics.TryGetProperty("totalTime", out var time)
                    && time.GetString() is string duration && duration.EndsWith('s')
                    && decimal.TryParse(duration.AsSpan(0, duration.Length - 1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds))
                {
                    row.Seconds += seconds;
                }
                else
                {
                    row.Missing++;
                }
                rows[key] = row;
            }
        }
        if (rows.Count == 0)
        {
            Console.WriteLine("No recorded actions. Bazel may already have up-to-date outputs.");
            return;
        }
        var hits = rows.Where(pair => pair.Key.Hit).Sum(pair => pair.Value.Count);
        Console.WriteLine($"Recorded actions {rows.Values.Sum(row => row.Count)}, cache hits {hits}");
        Console.WriteLine("Cumulative action time (parallel actions overlap)");
        foreach (var ((action, runner, hit), row) in rows.OrderByDescending(pair => pair.Value.Seconds).ThenBy(pair => pair.Key.Action, StringComparer.Ordinal))
        {
            var duration = row.Missing == 0 ? FormattableString.Invariant($"{row.Seconds:F3}s") : "unknown";
            var result = hit ? "cache hit" : "executed";
            Console.WriteLine($"  {duration,10}  {row.Count} x {action}  {result} ({runner})");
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
