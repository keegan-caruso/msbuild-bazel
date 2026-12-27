global using System.Diagnostics;
global using System.Text.Json;
global using System.Text.Json.Nodes;
global using static System.IO.Path;
using System.Security.Cryptography;
using System.Text.Encodings.Web;

internal sealed partial class Qualification
{
    private static readonly string Rules = Resolved(Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_ROOT") ?? ".");
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    // Follow symlinked Bazel output directories before resolving relative tool links.
    private static string Resolved(string path, int depth = 0)
    {
        Require(depth < 40, "Too many symbolic links at " + path);
        var full = GetFullPath(path);
        var current = GetPathRoot(full)!;
        foreach (var part in full[current.Length..].Split(DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Combine(current, part);
            current = File.ResolveLinkTarget(next, false) is { } target ? Resolved(target.FullName, depth + 1) : next;
        }
        Require(Path.Exists(current), current);
        return current;
    }

    private static string Python => Env("RULES_MSBUILD_PYTHON", "python3");
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static string Literal(object value) => JsonSerializer.Serialize(value, Plain);

    private sealed class Options(string[] arguments)
    {
        private readonly List<string> remaining = [.. arguments];
        public bool Flag(string name) => remaining.Remove("--" + name);
        public string? Value(string name)
        {
            var key = "--" + name;
            int index = remaining.FindIndex(x => x == key || x.StartsWith(key + "=", StringComparison.Ordinal));
            if (index < 0) return null;
            string item = remaining[index];
            remaining.RemoveAt(index);
            if (item != key) return item[(key.Length + 1)..];
            if (index == remaining.Count || remaining[index].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Missing value for " + key);
            item = remaining[index];
            remaining.RemoveAt(index);
            return item;
        }

        public IEnumerable<string> Values(string name)
        {
            while (Value(name) is string value) yield return value;
        }

        public string[] Many(string name)
        {
            int index = remaining.IndexOf("--" + name);
            if (index < 0) return [.. Values(name)];
            string[] items = [.. remaining.Skip(index + 1).TakeWhile(x => !x.StartsWith("--", StringComparison.Ordinal))];
            Require(items.Length > 0, "Missing values for --" + name);
            remaining.RemoveRange(index, items.Length + 1);
            return items;
        }

        public int? Positive(string name) => Value(name) is string value
            ? int.TryParse(value, out var n) && n > 0 ? n : throw new ArgumentException("--" + name + " must be positive")
            : null;

        public string[] Paths(int count)
        {
            if (remaining.Count != count || remaining.Any(x => x.StartsWith("--", StringComparison.Ordinal)))
                throw new ArgumentException($"Expected {count} paths, got {string.Join(' ', remaining)}");
            return remaining.Select(GetFullPath).ToArray();
        }
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static JsonNode Read(string path) => JsonNode.Parse(File.ReadAllBytes(path))!;
    private static void Write(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value, Format) + "\n");
    private static string Runtime(string sdk) => sdk[..sdk.LastIndexOf('.')] + ".0";

    private static void Fresh(string path)
    {
        Require(!Path.Exists(path), $"Expected a new directory at {path}");
        Directory.CreateDirectory(path);
    }

    private static void CopyTree(string source, string destination, bool link = false, bool excludeBuildOutputs = false)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if (entry.Name.StartsWith("bazel-", StringComparison.Ordinal) || entry.Name == "MODULE.bazel.lock") continue;
            if (excludeBuildOutputs && entry is DirectoryInfo && entry.Name is "bin" or "obj") continue;
            var path = Combine(destination, entry.Name);
            if (entry is DirectoryInfo) CopyTree(entry.FullName, path, link, excludeBuildOutputs);
            else if (link) File.CreateHardLink(path, entry.FullName);
            else File.Copy(entry.FullName, path);
        }
    }

    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;

    private static string Bazel => Env("RULES_MSBUILD_BAZEL", Env("RULES_MSBUILD_BAZELISK", "bazelisk"));
    private sealed record Result(int Status, string Output, string Errors = "")
    {
        public string Log => Output + Errors;
        public string[] Lines => Log.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    // Tests inject only the external process boundary, including its command, cwd and environment.
    private Func<ProcessStartInfo, Result>? simulate { get; init; }
    private Result Run(string cwd, string[] args, string? log = null, int seconds = 7200, bool? success = true,
                       string? executable = null, Dictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(executable ?? Bazel)
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, UseShellExecute = false,
        };
        start.Environment["USE_BAZEL_VERSION"] = Env("USE_BAZEL_VERSION", File.ReadAllText(Combine(Rules, ".bazelversion")).Trim());
        if (executable is null)
        {
            if (OperatingSystem.IsWindows() && GetExtension(Bazel).Equals(".sh", StringComparison.OrdinalIgnoreCase))
            {
                start.FileName = Env("RULES_MSBUILD_BASH", "");
                Require(start.FileName.Length > 0, "Set RULES_MSBUILD_BASH for a shell launcher");
                start.ArgumentList.Add(Bazel);
            }
            var mode = Env("RULES_MSBUILD_BAZEL_MODE", "server");
            Require(mode is "batch" or "server", "RULES_MSBUILD_BAZEL_MODE must be batch or server");
            if (mode == "batch" && !args.TakeWhile(x => x != "--").Contains("--batch")) start.ArgumentList.Add("--batch");
        }
        if (environment != null)
            foreach (var (key, value) in environment) start.Environment[key] = value;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var result = simulate?.Invoke(start) ?? Execute(start, seconds);
        if (log != null) File.WriteAllText(log, result.Log);
        if (success.HasValue && success.Value != (result.Status == 0))
            throw new InvalidOperationException($"{start.FileName} exited {result.Status} {log}\n{result.Log[Math.Max(0, result.Log.Length - 5000)..]}");
        return result;
    }

    private static Result Execute(ProcessStartInfo start, int seconds)
    {
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(seconds)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(start.FileName);
        }
        return new(process.ExitCode, stdout.Result, stderr.Result);
    }
}
