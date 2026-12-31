global using static ExecutionLogs;
global using static SafePaths;
global using static Harness;
global using System.Text;
global using System.Xml.Linq;
global using System.IO.Compression;
global using System.Security.Cryptography;
global using static RecoveryTools;
using System.Runtime.InteropServices;

internal static partial class Measurement
{
    static readonly string Repo = TestRoot;
    static readonly string Upstream = Combine(Repo, "tests/graph_build/upstream");
    static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value)!;
    static void Separate(params string[] paths)
    {
        foreach (var path in paths)
        {
            Require(paths.Count(p => (p + "/").StartsWith(path + "/", StringComparison.Ordinal)) == 1, $"Overlapping paths at {path}");
        }
    }
    static ProcessStartInfo Command(string cwd, params string[] args) => new(args[0], args.Skip(1)) { WorkingDirectory = cwd };
    static int Run(ProcessStartInfo command, string log, int timeout = 3600, bool requireSuccess = true) =>
        BazelRunner.StreamLog(command, log, requireSuccess, timeout);

    static void Trim(string results, string? bind = null, int gib = 12)
    {
        if (File.Exists("/usr/sbin/fstrim")) Run(Command(results, "/usr/sbin/fstrim", "/"), Combine(results, "fstrim.log"));
        if (bind != null) RequireSpace(new DriveInfo(GetFullPath(bind)), gib, "Insufficient physical host disk headroom");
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

    static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["self-test"]: SelfTest(); break;
                case ["actions", var file]: Console.WriteLine(JsonSerializer.Serialize(GraphActions(file))); break;
                case ["compare", var raw, var graph, .. var rest]:
                    var choice = new ParsedOptions(rest, "", "--case")["--case"];
                    var r = Read(raw);
                    Require(choice is "body" or "api" or "unchanged" && (string?)r["case"] == choice, "Unexpected raw case");
                    var selected = choice == "unchanged" ? "whole-recovery" : choice;
                    var g = JsonNode.Parse(File.ReadAllText(graph))!.AsArray().Single(x => (string?)x!["case"] == selected);
                    Console.WriteLine(Compare(r, g!.AsObject()));
                    break;
                case ["verify", var workspace, var previous, var evidence]:
                    Verify(GetFullPath(workspace), GetFullPath(previous), GetFullPath(evidence));
                    break;
                case ["raw" or "recovered", ..]:
                    Require(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64, "Requires Linux ARM64");
                    if (args[0] == "raw") Raw(args[1..]); else Recovered(args[1..]);
                    break;
                default: throw new ArgumentException("Expected raw, recovered, verify, compare, actions or self-test");
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
