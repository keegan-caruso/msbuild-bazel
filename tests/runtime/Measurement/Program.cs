global using System.Diagnostics;
global using System.Text;
global using System.Text.Json;
global using System.Text.Json.Nodes;
global using System.Xml.Linq;
global using System.IO.Compression;
global using System.Security.Cryptography;
global using static System.IO.Path;
global using static RecoveryTools;
using System.Runtime.InteropServices;

internal static partial class Measurement
{
    static readonly string Repo = Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_ROOT") ?? Environment.CurrentDirectory;
    static readonly string Upstream = Combine(Repo, "tests/graph_build/upstream");
    static JsonObject Read(string file) => JsonNode.Parse(File.ReadAllText(file))!.AsObject();
    static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value)!;
    static void Write(string file, object value) => File.WriteAllText(file, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
    static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }
    static string Fresh(string path)
    {
        Check(!Path.Exists(path), "Expected a fresh path: " + path);
        return Directory.CreateDirectory(path).FullName;
    }
    static void Separate(params string[] paths)
    {
        foreach (var path in paths)
        {
            Check(paths.Count(p => (p + "/").StartsWith(path + "/", StringComparison.Ordinal)) == 1, $"Overlapping paths at {path}");
        }
    }
    static void CopyTree(string source, string destination)
    {
        Fresh(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            var target = Combine(destination, GetFileName(entry));
            if (Directory.Exists(entry)) CopyTree(entry, target);
            else File.Copy(entry, target);
        }
    }
    static ProcessStartInfo Command(string cwd, params string[] args)
    {
        var command = new ProcessStartInfo(args[0]) { WorkingDirectory = cwd };
        foreach (var arg in args.Skip(1)) command.ArgumentList.Add(arg);
        return command;
    }
    static int Run(ProcessStartInfo command, string log, int timeout = 3600, bool requireSuccess = true)
    {
        command.RedirectStandardOutput = command.RedirectStandardError = true;
        using var output = TextWriter.Synchronized(new StreamWriter(log));
        using var process = Process.Start(command)!;
        process.OutputDataReceived += (_, row) => { if (row.Data != null) output.WriteLine(row.Data); };
        process.ErrorDataReceived += (_, row) => { if (row.Data != null) output.WriteLine(row.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(timeout * 1000))
        {
            process.Kill(true);
            process.WaitForExit();
            throw new TimeoutException(log);
        }
        process.WaitForExit();
        Check(!requireSuccess || process.ExitCode == 0, $"{command.FileName} exited {process.ExitCode}, see {log}");
        return process.ExitCode;
    }
    static void Trim(string results, string? bind = null, int gib = 12)
    {
        Run(Command(results, "fstrim", "/"), Combine(results, "fstrim.log"));
        if (bind != null) Check(new DriveInfo(GetFullPath(bind)).AvailableFreeSpace >= ((long)gib << 30), "Insufficient physical host disk headroom");
    }
    static double Seconds(long start) => Stopwatch.GetElapsedTime(start).TotalSeconds;
    static JsonObject Mutation => Read(Combine(Upstream, "runtime_source_host_edit.json"));
    static Dictionary<string, byte[]> Originals(string workspace, JsonObject mutation, bool both) =>
        new[] { "implementation", "reference" }.Take(both ? 2 : 1).Select(k => (string)mutation[k]!)
            .ToDictionary(name => name, name => File.ReadAllBytes(Combine(workspace, name)));
    static void Apply(string root, Dictionary<string, byte[]> edits)
    {
        foreach (var (name, data) in edits) File.WriteAllBytes(Combine(root, name), data);
    }

    sealed class Options
    {
        readonly Dictionary<string, string> values = [];
        public Options(IEnumerable<string> args, string flags, string options)
        {
            using var iterator = args.GetEnumerator();
            while (iterator.MoveNext())
            {
                var parts = iterator.Current.Split('=', 2);
                var name = parts[0];
                if (flags.Split(' ').Contains(name) && parts.Length == 1) values.Add(name, "true");
                else if (options.Split(' ').Contains(name) && (parts.Length == 2 || iterator.MoveNext()))
                    values.Add(name, parts.Length == 2 ? parts[1] : iterator.Current);
                else throw new ArgumentException("Unexpected or incomplete option " + name);
            }
        }
        public string? this[string key] => values.GetValueOrDefault("--" + key);
        public bool Has(string key) => this[key] != null;
        public string Require(string key) => this[key] ?? throw new ArgumentException("Missing --" + key);
    }

    static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["self-test"]: SelfTest(); break;
                case ["actions", var file]: Console.WriteLine(JsonSerializer.Serialize(GraphActions(file))); break;
                case ["compare", var raw, var graph, .. var rest]:
                    var choice = new Options(rest, "", "--case").Require("case");
                    var r = Read(raw);
                    Check(choice is "body" or "api" or "unchanged" && (string?)r["case"] == choice, "Unexpected raw case");
                    var selected = choice == "unchanged" ? "whole-recovery" : choice;
                    var g = JsonNode.Parse(File.ReadAllText(graph))!.AsArray().Single(x => (string?)x!["case"] == selected);
                    Console.WriteLine(Compare(r, g!.AsObject()));
                    break;
                case ["verify", var workspace, var previous, var evidence, .. var flags]:
                    Verify(GetFullPath(workspace), GetFullPath(previous), GetFullPath(evidence), new Options(flags, "--sdk-absent", "").Has("sdk-absent"));
                    break;
                case ["raw" or "recovered", ..]:
                    Check(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64, "Requires Linux ARM64");
                    if (args[0] == "raw") Raw(args[1..]); else Recovered(args[1..]);
                    break;
                default: throw new ArgumentException("Expected raw, recovered, verify, compare, actions or self-test");
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
