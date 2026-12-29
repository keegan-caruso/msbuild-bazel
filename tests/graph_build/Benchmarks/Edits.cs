internal sealed partial class Qualification
{
    private JsonNode Chain(string root, int count = 3)
    {
        Fresh(root);
        return GraphChain.Create(root, count, ReleaseSdkVersion, args => Dot(Rules, args));
    }

    private void Synthetic(Options options) => Temporary(folder =>
    {
        int projects = options.Positive("projects") ?? 32, samples = options.Positive("samples") ?? 3;
        bool generated = options.Flag("generated"), conservative = options.Flag("conservative");
        options.Paths(0);
        Require(projects >= 2, "Expected at least two projects");
        Environment.SetEnvironmentVariable("RULES_MSBUILD_GRAPH_PROFILE", "1");
        string[] engines = ["graph", "raw"];
        string root = Combine(folder, "graph");
        var contract = Chain(root, projects);
        Chain(Combine(folder, "raw"), projects);
        contract["Properties"]!["DisableTransitiveProjectReferences"] = "true";
        if (generated)
        {
            foreach (var engine in engines)
                Edit(Combine(folder, engine, "Directory.Build.props"), "</PropertyGroup>",
                    "<DisableTransitiveProjectReferences>true</DisableTransitiveProjectReferences></PropertyGroup>");
            Dot(Rules, Tool("ProjectSync"), root, Combine(Sdk, "sdk", ReleaseSdkVersion), (string)contract["Entry"]!);
            contract = Read(Combine(root, "graph.generated.json"));
            foreach (var (path, project) in contract["Projects"]!.AsObject())
            {
                foreach (var input in Directory.GetFiles(Combine(root, GetDirectoryName(path)!, "obj")))
                    project!["Inputs"]!.AsArray().Add(GetRelativePath(root, input).Replace('\\', '/'));
                if (conservative)
                    foreach (var configuration in project!["Configurations"]!.AsArray())
                    {
                        configuration!["ReferenceBoundary"] = false;
                        configuration["DependencyCopies"] = new JsonObject();
                    }
            }
        }
        else
            for (int i = 0; i < projects; i++)
            {
                var project = contract["Projects"]![Project($"P{i}")]!;
                project["ReferenceBoundary"] = true;
                project["DependencyCopies"] = JsonSerializer.SerializeToNode(Copies($"P{i}", Enumerable.Range(0, i).Select(n => $"P{n}")));
            }
        string manifest = Combine(folder, "contract.json"), report = Combine(folder, "report.json");
        Write(manifest, contract);
        var runs = new List<JsonNode>();
        void Build(string engine, string edit, int sample = 0)
        {
            string workspace = Combine(folder, engine);
            if (edit != "seed")
            {
                string extra = edit == "api" ? $"public static int Added{sample}() => 3;" : "";
                File.WriteAllText(Combine(workspace, "P0/Code.cs"), $"public class P0 {{ public static int Value() => {sample + 2}; {extra} }}");
            }
            if (engine == "graph")
                foreach (var project in contract["Projects"]!.AsObject().Select(p => p.Value!))
                    foreach (var config in project["Configurations"]?.AsArray().AsEnumerable() ?? [project])
                        foreach (var output in config!["OutputDirectories"]!.Deserialize<string[]>()!)
                        {
                            var directory = Inside(workspace, output);
                            if (Directory.Exists(directory)) Directory.Delete(directory, true);
                        }
            string[] args = engine == "graph" ? [Tool("GraphBuild"), "build", workspace, manifest, report]
                : ["msbuild", Combine(workspace, (string)contract["Entry"]!), "-graphBuild", "-m:4", "-t:Build", "-p:Configuration=Release",
                    "-p:UseSharedCompilation=false", "-p:DisableTransitiveProjectReferences=true", "-nologo", "-verbosity:quiet"];
            double elapsed = Timed(() => Dot(Rules, args));
            var row = engine == "graph" ? Read(report) : new JsonObject();
            row["engine"] = engine;
            row["wallSeconds"] = elapsed;
            row["edit"] = edit;
            if (edit != "seed") Require(Dot(Rules, Combine(workspace, $"P{projects - 1}/bin/Release/net11.0/P{projects - 1}.dll")) == (sample + 2).ToString(), edit);
            runs.Add(row);
        }
        foreach (string engine in engines) Build(engine, "seed");
        var medians = new Dictionary<string, Dictionary<string, double>>();
        foreach (string edit in new[] { "body", "api" })
        {
            for (int i = 0; i < samples; i++) foreach (string engine in engines) Build(engine, edit, i);
            medians[edit] = engines.ToDictionary(e => e, e =>
            {
                var values = runs.Where(r => (string)r["engine"]! == e && (string)r["edit"]! == edit).Select(r => (double)r["wallSeconds"]!).Order().ToArray();
                return (values[(samples - 1) / 2] + values[samples / 2]) / 2;
            });
        }
        Print(new { generated, conservative, restoreIncluded = false, projects, samples, medians, runs });
    });

    private void Edits(Options options)
    {
        string[] only = options.Many("only");
        int samples = options.Positive("samples") ?? 1;
        var runner = GetFullPath(options.Value("runner") ?? Tool("GraphBuild"));
        var rawState = options.Value("raw-state") ?? "warm";
        var packageState = options.Value("package-state") ?? "retained";
        Require(rawState is "warm" or "clean" && packageState is "retained" or "fresh", "Unknown state");
        bool restore = options.Flag("raw-restore"), profile = options.Flag("profile");
        var paths = options.Paths(4);
        string root = Resolved(paths[0]), results = Directory.CreateDirectory(paths[3]).FullName;
        var contract = Read(paths[1]);
        var edits = Read(paths[2]).AsArray().OfType<JsonObject>().ToArray();
        File.Copy(paths[1], Combine(results, "contract.json"), true);
        File.Copy(paths[2], Combine(results, "edits.json"), true);
        var projects = contract["Projects"]!.AsObject().SelectMany(p => (p.Value!["Configurations"]?.AsArray() ?? []).Prepend(p.Value)).ToArray();
        string[] Declared(string key) => [.. projects.SelectMany(p => p![key]?.Deserialize<string[]>() ?? []).Distinct()];
        string[] dirs = [.. Declared("OutputDirectories").Select(path => Inside(root, path))];
        string[] files = [.. Declared("OutputFiles").Select(path => Inside(root, path))];
        var inputs = Declared("Inputs").Union(contract["SharedInputs"]!.Deserialize<string[]>()!).ToHashSet();
        var properties = contract["Properties"]!.AsObject().Select(pair => $"-p:{pair.Key}={pair.Value}").ToArray();
        var runnerSha256 = Digest(runner);
        var packages = Combine(root, ".nuget");
        var environment = new Dictionary<string, string> { ["DOTNET_HOST_PATH"] = Dotnet, ["NUGET_PACKAGES"] = packages, ["MSBUILDDISABLENODEREUSE"] = "1" };
        if (profile) environment["RULES_MSBUILD_GRAPH_PROFILE"] = "1";
        string bundled = $"-p:NETCoreSdkBundledVersionsProps={Sdk}/sdk/{contract["SdkVersion"]}/Microsoft.NETCoreSdk.BundledVersions.props";
        string[] raw = ["msbuild", Combine(root, (string)contract["Entry"]!), "-graphBuild", "-m:4", "-t:Build", "-nologo",
            "-p:UseSharedCompilation=false", bundled, $"-p:PathMap={root}=/_/workspace%2C{Sdk}=/_/sdk", .. properties];
        double Execute(string label, params string[] args) => Timed(() =>
            Run(root, args, Combine(results, label + ".log"), executable: Dotnet, environment: environment));

        void Clear()
        {
            foreach (string dir in dirs) if (Directory.Exists(dir)) Directory.Delete(dir, true);
            foreach (string file in files) File.Delete(file);
        }
        JsonNode Graph(string label)
        {
            if (packageState == "fresh" && Directory.Exists(Inside(root, ".nuget"))) Directory.Delete(packages, true);
            Clear();
            var report = Combine(results, label + ".json");
            double elapsed = Execute(label, runner, "action", root, paths[1], report);
            var row = Read(report);
            row["wallSeconds"] = elapsed;
            return row;
        }
        Dictionary<string, string> Snapshot() => dirs.Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Union(files.Where(File.Exists)).Where(f => GetExtension(f) is ".dll" or ".pdb" or ".json" or ".xml" or ".trie" or ".resources")
            .ToDictionary(f => GetRelativePath(root, f), Digest);
        List<object> rows = [];
        Require(only.All(n => edits.Any(e => (string)e["name"]! == n)), "Unknown edit");
        for (int sample = 0; sample < samples; sample++)
        foreach (var edit in edits)
        {
            string name = (string)edit["name"]!, relative = (string)edit["path"]!;
            if (only.Length != 0 && !only.Contains(name)) continue;
            Require(name != "" && name == GetFileName(name) && inputs.Contains(relative), "Expected named edit to a declared input");
            string path = Inside(root, relative), after = (string)edit["after"]!;
            if (samples > 1)
            {
                string template = (string?)edit["sampleAfter"] ?? "";
                Require(template.Contains("${sample}"), "Repeated samples need distinct edits");
                after = template.Replace("${sample}", sample.ToString());
                name += "-" + sample;
            }
            byte[] original = File.ReadAllBytes(path);
            var changedText = Replace(new UTF8Encoding(false, true).GetString(original), (string)edit["before"]!, after, unique: true);
            try
            {
                Graph(name + "-baseline");
                Execute(name + "-raw-warmup", raw);
                File.WriteAllText(path, changedText);
                if (rawState == "clean") Clear();
                double? rawRestoreSeconds = null;
                if (restore)
                {
                    rawRestoreSeconds = 0;
                    var entries = contract["Entries"]?.Deserialize<string[]>();
                    int index = 0;
                    foreach (var entry in entries is { Length: > 0 } ? entries : [(string)contract["Entry"]!])
                        rawRestoreSeconds += Execute(name + "-raw-restore-" + index++, ["restore", Combine(root, entry), "--configfile",
                            Combine(root, ".package-source/NuGet.Config"), "--source", Combine(root, ".package-source"), "--packages", packages,
                            "-p:NuGetAudit=false", bundled, "-p:RestoreFallbackFolders=", "-p:RestoreAdditionalProjectSources=",
                            "-p:RestoreAdditionalProjectFallbackFolders=", .. properties.Where(x => !x.StartsWith("-p:TargetFramework=", StringComparison.OrdinalIgnoreCase))]);
                }
                double rawBuildSeconds = Execute(name + "-raw", raw);
                var control = Snapshot();
                var json = control.Keys.Where(f => GetExtension(f) == ".json").ToDictionary(p => p, p => File.ReadAllText(Combine(root, p)));
                File.WriteAllBytes(path, original);
                Graph(name + "-baseline-repeat");
                File.WriteAllText(path, changedText);
                var graph = Graph(name + "-graph");
                var outputs = Snapshot();
                var missing = control.Keys.Except(outputs.Keys).Order(StringComparer.Ordinal).ToArray();
                var extra = outputs.Keys.Except(control.Keys).Order(StringComparer.Ordinal).ToArray();
                var changed = outputs.Keys.Intersect(control.Keys).Where(p => outputs[p] != control[p]).Order(StringComparer.Ordinal).ToArray();
                var jsonDifferences = changed.Where(json.ContainsKey).ToDictionary(p => p, p => new { raw = json[p], graph = File.ReadAllText(Combine(root, p)) });
                rows.Add(new { name, rawState, runnerSha256, packageState, rawRestoreSeconds, rawEndToEndSeconds = rawBuildSeconds + rawRestoreSeconds,
                    rawBuildSeconds, graph, missing, extra, changed, jsonDifferences });
                Write(Combine(results, "summary.json"), rows);
                Print(new { name, rawBuildSeconds, graph, missing = missing.Length, extra = extra.Length, changed = changed.Length });
            }
            finally { File.WriteAllBytes(path, original); }
        }
    }

    private void Lanes() => Temporary(folder =>
    {
        foreach (var state in new[] { "warm", "clean" })
        {
            var root = Combine(folder, state);
            var contract = Chain(root);
            var stale = Combine(Directory.CreateDirectory(Combine(root, ".nuget")).FullName, "stale-marker");
            File.WriteAllText(stale, "old package expansion");
            File.WriteAllText(Combine(root, "P2/settings.json"), "{ // authored comment\n  \"value\": 1\n}\n");
            Edit(Combine(root, Project("P2")), "</Project>", """<ItemGroup><None Update="settings.json" CopyToOutputDirectory="Always" /></ItemGroup></Project>""");
            contract["Projects"]![Project("P2")]!["Inputs"]!.AsArray().Add("P2/settings.json");
            string manifest = Combine(folder, state + ".json"), edits = Combine(folder, "edits.json"), results = Combine(folder, state + "-results");
            Write(manifest, contract);
            Write(edits, new[] { new { name = "body", path = "P0/Code.cs", before = "=> 1;", after = "=> 2;", sampleAfter = "=> 2${sample};" } });
            Edits(new([root, manifest, edits, results, "--samples", "2", "--raw-state", state, "--raw-restore", "--profile", "--package-state", "fresh"]));
            var rows = Read(Combine(results, "summary.json")).AsArray();
            Require(!File.Exists(stale) && rows.Count == 2 && (string)rows[0]!["name"]! != (string)rows[1]!["name"]!, "Expected two fresh edits");
            foreach (var row in rows)
                Require((string)row!["packageState"]! == "fresh" && (string)row["rawState"]! == state && (double)row["rawRestoreSeconds"]! > 0
                    && (double)row["rawEndToEndSeconds"]! > (double)row["rawBuildSeconds"]! && row["graph"]!["operations"] != null
                    && new[] { "missing", "extra", "changed" }.All(k => row[k]!.AsArray().Count == 0), row.ToString());
        }
    });
}
