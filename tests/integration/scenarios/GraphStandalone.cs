internal sealed partial class Scenario
{
    // The Windows host runs the nested controls without Bazel's outer test launcher.
    private void StandaloneGraph(string name)
    {
        Check(name is "graph_tools" or "graph_native_tools" or "graph_protocols" or "graph_executable_smoke" or "graph_executable_launcher",
            "Expected a standalone acceptance scenario");
        if (name == "graph_executable_launcher")
        {
            string[] startup = standalone!;
            string RootBazel(params string[] args) => Invoke(startup[0], [.. startup[1..], .. args], stdoutOnly: true).Trim();
            RootBazel("build", "//tests/integration:launchers");
            string library = RootBazel("cquery", "//tests/integration:runfiles_library", "--output=files");
            Environment.SetEnvironmentVariable("RUNFILES_LIBRARY", Path.Combine(RootBazel("info", "output_base"), library));
            DirectProbe(name);
            return;
        }
        Copy("examples/quickstart/MODULE.bazel", Consumer + "/" + ModuleFile);
        Copy("global.json", Consumer + "/global.json");
        Replace(Consumer + "/" + ModuleFile, "\"../msbuild-bazel\"", JsonSerializer.Serialize(Rules.Replace('\\', '/')));
        Environment.SetEnvironmentVariable("GRAPH_GRAPHBUILD", Path.GetDirectoryName(StandaloneRunner()));
        Directory.SetCurrentDirectory(Consumer);
        GraphProbe(name);
    }

    private static string StandaloneRunner()
    {
        string root = Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_ROOT") ?? Environment.CurrentDirectory;
        string? path = Environment.GetEnvironmentVariable("RULES_MSBUILD_GRAPHBUILD");
        return Path.GetFullPath(path ?? Path.Combine(root, "tools/GraphBuild/bin/Release/net11.0/GraphBuild.dll"));
    }

    private static void GraphWorker(string path, string variant)
    {
        string root = Path.GetFullPath(path), runner = StandaloneRunner();
        string rules = Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_ROOT") ?? Environment.CurrentDirectory;
        Check(!Path.Exists(root) && new DirectoryInfo(root).LinkTarget == null, "Use a new worker directory");
        foreach (string output in new[] { "contract.json", "report.json" })
            Check(!Path.Exists(Path.Combine(Path.GetDirectoryName(root)!, output)), "Use a fresh parent directory");
        Directory.CreateDirectory(root);
        Copy(Path.Combine(rules, "global.json"), Path.Combine(root, "global.json"));
        In(root, () =>
        {
            var graph = Chain(references: true, restored: true);
            if (variant == "body") Replace(WCode, "=> 1", "=> 2");
            string manifest = Path.GetFullPath("../contract.json"), report = Path.GetFullPath("../report.json");
            Save(manifest, graph);
            Run(HostDotnet, runner, "build", root, manifest, report);
            Check(Run(HostDotnet, "P2/bin/Release/net11.0/P2.dll").Trim() == (variant == "body" ? "2" : "1"), variant);
            Console.WriteLine(Read(report));
        });
    }

    private static void ReplayOutputs(string workspace, string contract, string report, bool seed)
    {
        string root = Path.GetFullPath(workspace), runner = StandaloneRunner();
        Check(Directory.Exists(root), root);
        contract = Path.GetFullPath(contract);
        report = Path.GetFullPath(report);
        var declarations = Json(contract)["Projects"]!.AsObject().SelectMany(project =>
            (project.Value!["Configurations"]?.AsArray() ?? new JsonArray()).Prepend(project.Value));
        string Output(string relative)
        {
            string path = root;
            Check(!Path.IsPathRooted(relative), relative);
            foreach (var segment in relative.Replace('\\', '/').Split('/'))
            {
                Check(segment is not ("" or "." or ".."), relative);
                path = Path.Combine(path, segment);
                Check(new FileInfo(path).LinkTarget == null, "Linked output: " + path);
            }
            return path;
        }
        var directories = new HashSet<string>();
        var files = new HashSet<string>();
        foreach (var item in declarations)
        {
            foreach (var file in item!["OutputFiles"]?.AsArray() ?? []) files.Add(Output(file!.ToString()));
            foreach (var dir in item["OutputDirectories"]!.AsArray()) directories.Add(Output(dir!.ToString()));
        }
        Dictionary<string, string> Inventory()
        {
            var candidates = directories.Where(Directory.Exists).SelectMany(dir =>
                Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                .Where(path => !path.EndsWith(".AssemblyReference.cache", StringComparison.Ordinal));
            return files.Where(File.Exists).Union(candidates).ToDictionary(p => Path.GetRelativePath(root, p), Hash);
        }
        void Build(string target)
        {
            foreach (string path in directories)
                if (Directory.Exists(path)) Directory.Delete(path, true);
            foreach (string path in files)
                if (File.Exists(path)) File.Delete(path);
            Run(HostDotnet, runner, "action", root, contract, target);
        }
        if (seed) Build(Path.ChangeExtension(report, ".seed.json"));
        var before = Inventory();
        Check(before.Count > 0, "Build the staged workspace once before checking rebuild");
        Build(report);
        var after = Inventory();
        string[] differences = [.. before.Keys.Union(after.Keys).Where(path => before.GetValueOrDefault(path) != after.GetValueOrDefault(path))];
        Check(differences.Length == 0, "Rebuild mismatch: " + string.Join(", ", differences.Take(20)));
        Console.WriteLine($"{Json(report)["evaluatedProjects"]} configured projects, all {before.Count} output files match the seed");
    }
}
