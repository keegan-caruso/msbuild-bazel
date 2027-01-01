internal sealed partial class Qualification
{
    private void Avalonia(Options options)
    {
        string? seedEvidence = options.Value("seed-evidence");
        string output = Required(options, "output-base");
        // Read positionals before --only, whose values extend to the next option.
        string[] only = options.Many("only");
        Require(only.All(value => value is "xaml" or "body" or "api" or "tool"), "Expected --only xaml body api tool");
        var paths = options.Paths(2);
        string root = Resolved(paths[0]), results = Directory.CreateDirectory(paths[1]).FullName;
        var contract = Read(Combine(root, "graph.generated.json"));
        string entry = (string)contract["Entry"]!;
        Require(GetFileName(entry) == "Avalonia.Themes.Simple.csproj", "Expected SimpleTheme graph");
        string upstream = GetDirectoryName(GetDirectoryName(GetDirectoryName(entry)))!;
        var declarations = contract["Projects"]!.AsObject().SelectMany(project =>
            project.Value!["Configurations"] is JsonArray { Count: > 0 } variants ? variants.Select(v => v!) : [project.Value!]).ToArray();
        string[] outputs = declarations.SelectMany(project => project["OutputDirectories"]!.Deserialize<string[]>()!).Distinct().ToArray();
        int count = declarations.Count(project => project["OutputDirectories"]!.AsArray().Count > 0);
        Require(count == 23, "Expected 23 output-bearing SimpleTheme projects");
        string[] startup = ["--output_base=" + output];
        Dictionary<string, string> environment = new() { ["USE_BAZEL_VERSION"] = "9.4.0" };
        string probe = Directory.CreateDirectory(Combine(results, "inspect")).FullName;
        File.Copy(Combine(Rules, "tests/fixtures/Inspect.cs.txt"), Combine(probe, "Program.cs"), overwrite: true);
        File.WriteAllText(Combine(probe, "Inspect.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>");
        Run(root, ["build", Combine(probe, "Inspect.csproj"), "-c", "Release", "-p:UseSharedCompilation=false"],
            Combine(results, "inspect-build.log"), executable: Dotnet, environment: environment);
        string program = Combine(probe, "bin/Release/net11.0/Inspect.dll");
        List<object> rows = [];
        void Invoke(string label, params string[] args) => Run(root, [.. startup, .. args], Combine(results, label + ".log"), environment: environment);
        (JsonNode Report, JsonObject Hashes) Capture(string label, int expectedCount)
        {
            string artifact = Combine(root, "bazel-bin/graph.graph"), workspace = Combine(artifact, "workspace");
            var report = Read(Combine(artifact, "report.json"));
            var hashes = new JsonObject();
            foreach (var directory in outputs)
            {
                string path = Combine(workspace, directory);
                if (!Directory.Exists(path)) continue;
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    if (GetFileName(file).EndsWith(".AssemblyReference.cache", StringComparison.Ordinal)) continue;
                    hashes[GetRelativePath(workspace, file).Replace('\\', '/')] = JsonSerializer.SerializeToNode(new
                    {
                        sha256 = Digest(file), mode = OperatingSystem.IsWindows() ? 0x1b6 : (int)File.GetUnixFileMode(file) & 0x1ff,
                    });
                }
            }
            var runtime = JsonNode.Parse(Run(root, [program, "run", Combine(workspace, GetDirectoryName(entry)!, "bin/Release/net8.0")],
                executable: Dotnet, environment: environment).Output)!;
            Require((int)runtime["count"]! == expectedCount && runtime["resources"]!.Deserialize<string[]>()!.SequenceEqual(["!AvaloniaResources"]), Literal(runtime));
            Write(Combine(results, label + ".json"), new { report, runtime, outputs = hashes });
            var row = new { @case = label, evaluatedProjects = (int)report["evaluatedProjects"]!, runtime };
            rows.Add(row); Write(Combine(results, "summary.json"), rows); Print(row);
            return (report, hashes);
        }
        (JsonNode Report, JsonObject Hashes) Build(string label, int expectedCount)
        {
            Invoke(label, "build", "//:graph", "--jobs=4", "--spawn_strategy=linux-sandbox", "--remote_cache=", "--disk_cache=");
            return Capture(label, expectedCount);
        }
        Dictionary<string, byte[]> original = [];
        try
        {
            var seed = seedEvidence != null ? Read(seedEvidence)["outputs"]!.AsObject() : Capture("seed", 1).Hashes;
            if (seedEvidence == null) Invoke("stop-seed-worker", "shutdown");
            Invoke("clean-seed", "clean");
            var replay = Build("fresh-replay", 1);
            Require((int)replay.Report["evaluatedProjects"]! >= count && JsonNode.DeepEquals(replay.Hashes, seed), "Fresh rebuild differs from seed");
            var edits = Read(Combine(Here, "upstream/avalonia_edits.json")).AsArray();
            edits.Insert(0, JsonSerializer.SerializeToNode(new
            {
                name = "xaml", path = "src/Avalonia.Themes.Simple/SimpleTheme.xaml", before = "</Styles>",
                after = "  <Style Selector=\"Button\"><Setter Property=\"Opacity\" Value=\"0.73\" /></Style>\n</Styles>",
            }));
            foreach (var edit in edits)
            {
                string name = (string)edit!["name"]!;
                if (only.Length > 0 && !only.Contains(name)) continue;
                string path = Combine(root, upstream, (string)edit["path"]!);
                original[path] = File.ReadAllBytes(path);
                try
                {
                    File.WriteAllText(path, ReplaceAnchor(Encoding.UTF8.GetString(original[path]), (string)edit["before"]!, (string)edit["after"]!, true));
                    int expectedCount = name == "xaml" ? 2 : 1;
                    var cached = Build(name, expectedCount).Hashes;
                    Invoke(name + "-clean-control", "clean");
                    var fresh = Build(name + "-control", expectedCount).Hashes;
                    var differences = new
                    {
                        missing = cached.Select(p => p.Key).Except(fresh.Select(p => p.Key)).Order().ToArray(),
                        extra = fresh.Select(p => p.Key).Except(cached.Select(p => p.Key)).Order().ToArray(),
                        changed = cached.Where(p => fresh.ContainsKey(p.Key) && !JsonNode.DeepEquals(p.Value, fresh[p.Key])).Select(p => p.Key).Order().ToArray(),
                    };
                    Write(Combine(results, name + "-parity.json"), differences);
                    Require(differences.missing.Length + differences.extra.Length + differences.changed.Length == 0, Literal(differences));
                }
                finally { File.WriteAllBytes(path, original[path]); }
            }
            Console.WriteLine("PASS: SimpleTheme rebuild, selected edits (" + string.Join(", ", only.Length > 0 ? only : ["xaml", "body", "api", "tool"]) + "), runtime execution and fresh native output parity");
        }
        finally
        {
            foreach (var (path, content) in original) File.WriteAllBytes(path, content);
            Run(root, [.. startup, "shutdown"], success: null, environment: environment);
        }
    }
}
