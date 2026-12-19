using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

internal static class BuildExplanation
{
    // Preserve only the last observation of each action. A local incremental
    // build may omit unchanged actions entirely from the execution log.
    private sealed class History : Dictionary<string, Dictionary<string, string>>
    {
    }

    internal static async Task<int> Run(string root, string target, string[] args)
    {
        if (args.Length == 2)
        {
            var baseline = new History();
            await Compare(Path.GetFullPath(args[0], root), baseline, false);
            await Compare(Path.GetFullPath(args[1], root), baseline, true);
            return 0;
        }
        if (args.Length != 0)
        {
            throw new ArgumentException("Usage: bazel run //:explain [-- before.json after.json]");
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
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
            {
                return process.ExitCode;
            }
            var history = File.Exists(state) ? JsonSerializer.Deserialize<History>(await File.ReadAllTextAsync(state))! : new History();
            if (await Compare(log, history, true))
            {
                Directory.CreateDirectory(cache);
                var pending = state + "." + Guid.NewGuid();
                await File.WriteAllTextAsync(pending, JsonSerializer.Serialize(history));
                File.Move(pending, state, true);
            }
            return 0;
        }
        finally
        {
            temporary.Delete(true);
        }
    }

    private static async Task<bool> Compare(string path, History history, bool report)
    {
        await using var stream = File.OpenRead(path);
        var recorded = false;
        await foreach (var action in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, topLevelValues: true))
        {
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
        if (report && !recorded)
        {
            Console.WriteLine("No recorded actions. Bazel may already have up-to-date outputs.");
        }
        return recorded;
    }
}
