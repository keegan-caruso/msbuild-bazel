internal sealed partial class Qualification
{
    private const string EditSdk = "10.0.405";

    private static void SyntheticProject(string root, int number, int[] dependencies, string framework, string source, string methods = "", bool resource = false)
    {
        string name = $"P{number}";
        var folder = Directory.CreateDirectory(Combine(root, name)).FullName;
        string items = string.Concat(dependencies.Select(i => $"""<ProjectReference Include="../P{i}/P{i}.csproj" />"""));
        if (resource)
        {
            items += """<EmbeddedResource Include="Message.txt" LogicalName="message" />""";
            File.WriteAllText(Combine(folder, "Message.txt"), "original");
        }
        File.WriteAllText(Combine(root, Project(name)),
            $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>{framework}</TargetFramework></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>""");
        string value = dependencies.Length == 0 ? "1" : string.Join("+", dependencies.Select(i => $"P{i}.Value()"));
        File.WriteAllText(Combine(folder, source),
            $"public static class {name} {{ public static int Value() => {value}; {methods}}}");
    }

    private static void SyntheticFixture(string root, int count)
    {
        Require(count >= 2, "Expected at least two projects");
        Fresh(root);
        Write(Combine(root, "global.json"), new { sdk = new { version = EditSdk, rollForward = "disable" } });
        FanoutModule(root, Rules);
        var inputs = new List<string> { "global.json" };
        var projects = new Dictionary<string, object>();
        for (int i = 0; i < count; i++)
        {
            SyntheticProject(root, i, i == 0 ? [] : [i - 1], "net10.0", "Value.cs", resource: i == 0);
            string project = Project($"P{i}");
            List<string> files = [project, $"P{i}/Value.cs"];
            if (i == 0) files.Add("P0/Message.txt");
            inputs.AddRange(files);
            projects[project] = new { Inputs = files, OutputDirectories = new[] { $"P{i}/bin/Release/net10.0", $"P{i}/obj/Release/net10.0" } };
        }
        Write(Combine(root, "contract.json"), new
        {
            Version = 1, Entry = Project($"P{count - 1}"), SdkVersion = EditSdk,
            Properties = new { Configuration = "Release" }, SharedInputs = new[] { "global.json" }, Projects = projects
        });
        File.WriteAllText(Combine(root, "BUILD.bazel"), $"""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_runner")
            msbuild_graph_runner(name="runner")
            msbuild_graph(name="benchmark",runner=":runner",contract="contract.json",srcs={Literal(inputs)})

            """);
    }

    private void SyntheticEdits(string output)
    {
        Fresh(output);
        string workspace = Combine(output, "bazel"), raw = Combine(output, "raw");
        SyntheticFixture(workspace, 4);
        CopyTree(workspace, raw);
        string[] startup = ["--output_base=" + Combine(output, "base"), "--ignore_all_rc_files"];
        if (Env("RULES_MSBUILD_BAZEL_MODE", "server") == "batch") startup = ["--batch", .. startup];
        var rows = new List<JsonNode>();
        void Build(string root, string? dotnet = null)
        {
            bool bazel = dotnet == null;
            string engine = bazel ? "bazel" : "raw";
            string leaf = Combine(root, "P0/Value.cs"), resource = Combine(root, "P0/Message.txt"), original = File.ReadAllText(leaf);
            string products = bazel ? Combine(root, "bazel-bin/benchmark.graph/workspace") : root;
            string? firstRef = null, firstImpl = null, previous = null;
            try
            {
                foreach (string edit in new[] { "cold", "noop", "body", "resource", "api" })
                {
                    if (edit == "body") Edit(leaf, "=> 1;", "=> 2;");
                    if (edit == "resource") File.WriteAllText(resource, "changed");
                    if (edit == "api") File.WriteAllText(leaf, Replace(original, "; }", "; public static int Added() => 3; }"));
                    string label = Combine(output, engine + "-" + edit), trace = label + ".execution.json";
                    string[] args = bazel
                        ? [.. startup, "build", "--jobs=2", "--disk_cache=", "--remote_cache=", "--output_groups=+diagnostics", "--execution_log_json_file=" + trace, "//:benchmark"]
                        : ["build", "P3/P3.csproj", "-c", "Release", "-m:2", "--nologo", "--disable-build-servers"];
                    double wallSeconds = MeasureEdit(root, label + ".log", dotnet, args);
                    string reference = Digest(Combine(products, "P0/obj/Release/net10.0/ref/P0.dll"));
                    string implementation = Digest(Combine(products, "P0/bin/Release/net10.0/P0.dll"));
                    var row = JsonSerializer.SerializeToNode(new { engine, @case = edit, wallSeconds, reference, implementation })!;
                    firstRef ??= reference;
                    firstImpl ??= implementation;
                    Require((reference != firstRef) == (edit == "api"), "Unexpected reference hash: " + label);
                    Require((implementation == firstImpl) == (edit is "cold" or "noop") &&
                        (implementation == previous) == (edit == "noop"), "Unexpected implementation hash: " + label);
                    previous = implementation;
                    if (bazel)
                    {
                        var actions = RecoveryTools.GraphActions(trace, "MSBuildGraph").Where(a => (bool?)a["cacheHit"] != true)
                            .Select(a => (string)a["targetLabel"]!).ToArray();
                        Require(actions.Length == (edit == "noop" ? 0 : 1), "Unexpected graph executions: " + label);
                        row["graphActions"] = JsonSerializer.SerializeToNode(actions);
                        row["graphReport"] = Read(Combine(root, "bazel-bin/benchmark.graph/report.json"));
                    }
                    rows.Add(row);
                    Write(Combine(output, "results.json"), rows);
                }
            }
            finally
            {
                File.WriteAllText(leaf, original);
                File.WriteAllText(resource, "original");
            }
        }

        // Query after the cold build so SDK acquisition stays in the Bazel timer.
        try
        {
            Build(workspace);
            string binary = Run(workspace, [.. startup, "cquery", "@dotnet//:dotnet", "--output=files"]).Output.Trim();
            string execRoot = Run(workspace, [.. startup, "info", "execution_root"]).Output.Trim();
            string dotnet = Resolved(Combine(execRoot, binary));
            Require(Run(raw, ["--version"], executable: dotnet).Output.Trim() == EditSdk, "Raw SDK mismatch");
            Build(raw, dotnet);
        }
        finally { Run(workspace, [.. startup, "shutdown"], success: null); }
        Console.WriteLine("Raw/Bazel body, resource and API timing controls passed");
    }

    private double MeasureEdit(string cwd, string log, string? dotnet, string[] args)
    {
        Dictionary<string, string>? environment = dotnet == null ? null : new()
        {
            ["DOTNET_ROOT"] = GetDirectoryName(dotnet)!, ["DOTNET_HOST_PATH"] = dotnet
        };
        int? exitCode = null;
        string? failure = null;
        double wallSeconds;
        long start = Stopwatch.GetTimestamp();
        try
        {
            exitCode = Run(cwd, args, log, 600, success: null, executable: dotnet, environment: environment).Status;
            Require(exitCode == 0, $"Build exited {exitCode}, see {log}");
        }
        catch (Exception error) when (exitCode == null) { failure = error.Message; throw; }
        finally
        {
            wallSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            string[] command = [dotnet ?? Bazel, .. args];
            Write(log + ".measurement.json", new { command, cwd, wallSeconds, exitCode, failure, timingScope = "end-to-end" });
        }
        return wallSeconds;
    }

    private void CompareRunners(Options options)
    {
        string[] runners = [Required(options, "baseline-runner"), Required(options, "candidate-runner")];
        int width = options.Positive("width") ?? 4, depth = options.Positive("depth") ?? 4, samples = options.Positive("samples") ?? 3;
        int count = checked(width * depth);
        string folder = options.Paths(1)[0], root = Combine(folder, "workspace");
        Fresh(folder);
        string methods = string.Concat(Enumerable.Range(0, 256).Select(i => $"public static int Method{i}(int value) => value + {i};\n"));
        for (int i = 0; i <= count; i++)
        {
            int[] dependencies = i == count ? [.. Enumerable.Range(count - width, width)] : i >= width ? [i - width] : [];
            SyntheticProject(root, i, dependencies, $"net{ReleaseSdkVersion.Split('.')[0]}.0", "Code.cs", methods);
        }
        List<object> rows = [];
        string[] files = ["graph.generated.json", "graph.generated.bzl"];
        Dictionary<string, string>? expected = null;
        Dictionary<string, List<double>> times = new() { ["baseline"] = [], ["candidate"] = [] };
        for (int sample = 0; sample < samples; sample++)
        foreach (int index in new[] { sample % 2, 1 - sample % 2 })
        {
            string mode = index == 0 ? "baseline" : "candidate";
            foreach (string file in files) File.Delete(Combine(root, file));
            double seconds = Timed(() => Run(Rules, [runners[index], root, Combine(Sdk, "sdk", ReleaseSdkVersion),
                Project($"P{count}"), "--package-build", "--resolve-references"], Combine(folder, $"{mode}-{sample}.log"), executable: Dotnet));
            var outputs = files.ToDictionary(name => name, name => Digest(Combine(root, name)));
            expected ??= outputs;
            Require(files.All(name => outputs[name] == expected[name]), "Runner declarations differ");
            Require(!Directory.EnumerateDirectories(root, "P*").Any(p => Directory.Exists(Combine(p, "bin")) ||
                Directory.Exists(Combine(p, "obj"))), "Qualification touched authored outputs");
            times[mode].Add(seconds);
            var row = new { mode, sample, seconds, outputs };
            rows.Add(row);
            Write(Combine(folder, "results.json"), rows);
            if (simulate == null) Print(row);
        }
        if (simulate == null) Print(times.ToDictionary(pair => pair.Key, pair => Median(pair.Value)));
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        return (values[(values.Count - 1) / 2] + values[values.Count / 2]) / 2;
    }
}
