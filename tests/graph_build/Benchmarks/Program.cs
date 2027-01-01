global using static SafePaths;
global using static Harness;
global using System.Text;

internal sealed partial class Qualification : BazelRunner
{
    private static string Here => Combine(Rules, "tests/graph_build");
    private static readonly string Sdk = Resolved(Env("RULES_MSBUILD_DOTNET_ROOT", GetDirectoryName(Environment.ProcessPath!)!));
    private static string Dotnet => Combine(Sdk, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    private static string Tool(string name) => GetFullPath(Env("RULES_MSBUILD_" + name.ToUpperInvariant(),
        Combine(Rules, $"tools/{name}/bin/Release/net11.0/{name}.dll")));

    private static int Main(string[] args)
    {
        Environment.SetEnvironmentVariable("DOTNET_ROOT", Sdk);
        Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", Dotnet);
        if (args is ["--measurement-child", var mode])
        {
            if (mode == "sleep") Thread.Sleep(10000);
            Console.WriteLine("failed");
            return 7;
        }
        if (args is ["--measure", var output, var executable, .. var arguments])
            return MeasureChild(output, executable, arguments);
        if (args is ["runtime", ..])
        {
            string[] adapter = [Combine(Rules, "scripts/managed.sh"), "tests/graph_build/upstream/Qualification/Qualification.csproj", "benchmark"];
            return Process.Run("bash", adapter.Concat(args.Skip(1))).ExitCode;
        }
        var suite = new Qualification();
        var options = new Options(args.Skip(1).ToArray());
        switch (args.FirstOrDefault())
        {
            case "avalonia": suite.Avalonia(options); break;
            case "sustained": suite.Sustained(options); break;
            case "snapshot":
                var paths = options.Paths(2);
                suite.Snapshot(paths[0], paths[1]);
                break;
            case "summarize":
                int runs = options.Positive("runs") ?? throw new ArgumentException("Missing --runs");
                int units = options.Positive("units") ?? throw new ArgumentException("Missing --units");
                Print(Summarize(options.Paths(1)[0], runs, units));
                break;
            case "synthetic-fixture":
                int count = options.Positive("projects") ?? 8;
                SyntheticFixture(options.Paths(1)[0], count);
                break;
            case "synthetic-edits": suite.SyntheticEdits(options.Paths(1)[0]); break;
            case "qualification": suite.CompareRunners(options); break;
            case "synthetic": suite.Synthetic(options); break;
            case "lanes" when args.Length == 1: suite.Lanes(); break;
            case "edits": suite.Edits(options); break;
            case "publish": suite.Publish(options); break;
            case "locked": suite.Locked(options); break;
            case "incremental": suite.Incremental(options); break;
            case "partitions": suite.Partitions(options, false); break;
            case "sdk": suite.Partitions(options, true); break;
            case "recovery": suite.Recovery(options); break;
            case "verify-sdk": suite.VerifySdk(options); break;
            case "verify-packages": suite.VerifyPackages(options); break;
            case "self-test" when args.Length == 1: suite.SelfTest(); break;
            default: throw new ArgumentException("Expected runtime, avalonia, sustained, snapshot, summarize, synthetic, synthetic-fixture, synthetic-edits, qualification, lanes, edits, publish, locked, incremental, partitions, sdk, recovery, verify-sdk, verify-packages or self-test. See benchmarks/README.md.");
        }
        return 0;
    }

    private static string Required(Options options, string key) =>
        GetFullPath(options.Required(key));

    private static void Temporary(Action<string> action)
    {
        using var temporary = new TemporaryDirectory("graph-benchmark-");
        action(Resolved(temporary.FullName));
    }

    private static string Inside(string root, string relative)
    {
        var path = GetFullPath(relative, root);
        Require(path.StartsWith(root + DirectorySeparatorChar, StringComparison.Ordinal), "Outside workspace: " + path);
        for (string? p = path; p != root; p = GetDirectoryName(p!))
            Require(p != null && new FileInfo(p).LinkTarget == null, "Unexpected link at " + p);
        return path;
    }

    private string Dot(string root, params string[] args) => Run(root, args, executable: Dotnet).Output.Trim();
    private static void Print(object value) => Console.WriteLine(Literal(value));

    private static double Timed(Action action)
    {
        var start = Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(start).TotalSeconds;
    }
}
