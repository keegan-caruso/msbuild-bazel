internal static partial class Measurement
{
    // Validate the complete cleanup plan before deleting any owned output.
    static void Clean(string raw, JsonObject contract)
    {
        static IEnumerable<string> Paths(JsonNode node, string key) => node[key]?.AsArray().Select(p => (string)p!) ?? [];
        var projects = contract["Projects"]!.AsObject().Select(p => p.Value!).ToArray();
        var nodes = projects.SelectMany(p => p["Configurations"]!.AsArray()).Select(x => x!).ToArray();
        var inputs = Paths(contract, "SharedInputs").Concat(contract["DefinitionDigests"]?.AsObject().Select(p => p.Key) ?? [])
            .Concat(projects.Concat(nodes).Append(contract["Restore"]!).SelectMany(n => Paths(n, "Inputs"))).ToHashSet();
        var directories = nodes.SelectMany(n => Paths(n, "OutputDirectories")).ToHashSet();
        var files = nodes.SelectMany(n => Paths(n, "OutputFiles")).Concat(Paths(contract["Restore"]!, "Outputs")).ToHashSet();
        foreach (var name in directories.Concat(files))
        {
            var parts = name.Split('/');
            Check(!IsPathRooted(name) && !parts.Any(p => p is "" or "." or "..") &&
                parts[0] is not (".nuget" or ".package-source" or ".qualification") && !inputs.Contains(name), name);
            var path = raw;
            foreach (var part in parts)
            {
                path = Combine(path, part);
                Check(new FileInfo(path).LinkTarget == null, "Symlink in output path: " + name);
            }
            if (directories.Contains(name)) Check(!inputs.Any(p => p.StartsWith(name + "/", StringComparison.Ordinal)), "Output overlaps input");
            else Check(!Directory.Exists(path), name);
        }
        foreach (var name in directories)
            if (Directory.Exists(Combine(raw, name))) Directory.Delete(Combine(raw, name), true);
        foreach (var name in files) File.Delete(Combine(raw, name));
    }

    static string Settings(JsonNode test, string directory, string evidence, string? graph = null)
    {
        var settings = Combine(directory, ".runsettings");
        if (test["filter"]?.GetValue<string>() is not { Length: > 0 } filter) return settings;
        var xml = XDocument.Load(settings);
        var config = xml.Root!.Element("RunConfiguration")!;
        var old = (string?)config.Element("TestCaseFilter");
        var value = (string.IsNullOrWhiteSpace(old) ? "" : $"({old})&") + $"({filter})";
        config.SetElementValue("TestCaseFilter", value);
        if (graph != null)
        {
            var generated = XDocument.Load(Combine(graph, "bazel-bin", (string)test["settings"]!));
            Check((string?)generated.Root!.Element("RunConfiguration")!.Element("TestCaseFilter") == value, "Suite filter differs");
        }
        var result = Combine(evidence, "raw.runsettings");
        xml.Save(result);
        return result;
    }
    static string[] VSTest(string host, string runner, string directory, JsonNode test, string settings, string trx) =>
        [Combine(host, "host.sh"), Combine(runner, "contentFiles/any/net9.0/vstest.console.dll"),
         Combine(directory, (string)test["assembly"]!), "/Settings:" + settings, "/Logger:trx;LogFileName=results.trx",
         "/ResultsDirectory:" + trx, "--", "RunConfiguration.DotNetHostPath=" + Combine(host, "host.sh")];

    static void Raw(string[] args)
    {
        var root = GetFullPath(args[0]);
        var raw = Combine(GetFullPath(args[1]), "raw-workspace");
        var assets = GetFullPath(args[2]);
        var results = GetFullPath(args[3]);
        var options = new Options(args.Skip(4), "--fresh-outputs --prepare-only", "--case --edit-token --host-space-path");
        var bind = options.Require("host-space-path");
        var kind = options["case"] ?? "unchanged";
        var token = options["edit-token"];
        bool fresh = options.Has("fresh-outputs");
        Check(kind is "body" or "api" or "unchanged" && (kind == "unchanged") == (token == null), "Invalid edit");
        Check(File.Exists(Combine(raw, ".qualification/Raw.dll")), "Expected a prepared raw workspace");
        Separate(root, raw, assets, results);
        Check(!Path.Exists(results), results);
        var contractFile = Combine(root, "graph.generated.json");
        var contract = Read(contractFile);
        Check(JsonNode.DeepEquals(contract, Read(Combine(raw, "graph.generated.json"))), "Graph contract differs");
        var suite = Read(Combine(root, "suite.json"));
        var app = Read(Combine(root, "application.json"));
        var tests = suite["tests"]!.AsArray();
        Check(tests.Count == 8, "Expected eight suites");
        if (!Directory.Exists(assets))
        {
            Fresh(assets);
            CopyTree(Combine(root, "bazel-bin", (string)suite["host"]!), Combine(assets, "host"));
            CopyTree(Combine(root, "bazel-bin/app_build.graph/workspace/bin/Release/net10.0"), Combine(assets, "app"));
            ZipFile.ExtractToDirectory(Combine(root, "suite-runner/vstest.nupkg"), Combine(assets, "runner"));
            Write(Combine(assets, "manifest.json"), Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories)
                .ToDictionary(p => GetRelativePath(assets, p), Hash));
        }
        foreach (var (name, hash) in Read(Combine(assets, "manifest.json"))) Check(Hash(Combine(assets, name)) == (string?)hash, name);
        if (options.Has("prepare-only")) { Console.WriteLine("Verified shared prerequisites. No timing collected."); return; }
        Fresh(results);
        var sdk = Environment.GetEnvironmentVariable("RULES_MSBUILD_DOTNET_ROOT")!;
        var scratch = Fresh(Combine(results, "scratch"));
        const string stable = "/__rules_msbuild_graph/output/workspace";
        string[] driver = ["bash", Combine(Upstream, "runtime_raw.sh"), sdk, raw, scratch, stable + "/.qualification/Raw.dll", stable, stable + "/graph.generated.json"];
        void Execute(string log, string cwd, string[] argv, string? proof = null)
        {
            var command = Command(cwd, argv);
            command.Environment["DOTNET_ROOT"] = sdk;
            command.Environment["DOTNET_HOST_PATH"] = Combine(sdk, "dotnet");
            command.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            command.Environment.Remove("RULES_MSBUILD_GRAPH_PROFILE");
            if (proof != null) command.Environment["TEST_UNDECLARED_OUTPUTS_DIR"] = proof;
            if (log == "app.log") command.Environment["RUNTIME_PROVIDER"] = "source";
            Run(command, Combine(results, log));
        }
        var mutation = Mutation;
        var originals = Originals(raw, mutation, true);
        foreach (var (name, data) in originals) Check(File.ReadAllBytes(Combine(root, name)).SequenceEqual(data), name);
        var changes = token == null ? [] : EditedSources(originals, mutation, kind, token);
        if (fresh) Clean(raw, contract);
        else Execute("baseline-build.log", raw, [.. driver, "build"]);
        try
        {
            Apply(raw, changes);
            Trim(results, bind);
            var clock = Stopwatch.StartNew();
            if (fresh)
            {
                var config = Directory.GetFiles(raw).Single(p => GetFileName(p).Equals("nuget.config", StringComparison.OrdinalIgnoreCase));
                Execute("restore.log", raw, [.. driver, "restore", GetFileName(config)]);
            }
            var restore = clock.Elapsed.TotalSeconds;
            Execute("build.log", raw, [.. driver, "build"]);
            var built = clock.Elapsed.TotalSeconds;
            var host = Combine(results, "host");
            CopyTree(Combine(assets, "host"), host);
            Publish(app, raw, host, false);
            var published = clock.Elapsed.TotalSeconds;
            Execute("app.log", raw, [Combine(host, "host.sh"), Combine(assets, "app/App.dll")], Combine(results, "app-proof"));
            foreach (var selection in tests)
            {
                var label = ((string)selection!["target"]!)[3..];
                var evidence = Fresh(Combine(results, label));
                var directory = Combine(raw, (string)selection["directory"]!);
                Execute(label + ".log", directory, VSTest(host, Combine(assets, "runner"), directory, selection,
                    Settings(selection, directory, evidence), Combine(evidence, "trx")), Combine(evidence, "proof"));
            }
            var end = clock.Elapsed.TotalSeconds;
            var (signatures, outcomes, _) = Audit(tests, results, Expected(app, raw, null, Combine(assets, "host")), true);
            Check(File.ReadAllText(Combine(results, "app.log")).Contains("Hello from source-built .NET"), "Source runtime app failed");
            var files = Products.Capture(raw, contract);
            var row = Node(new
            {
                @case = kind, freshOutputs = fresh, editToken = token, contractSha256 = Hash(contractFile),
                sourceEdits = changes.Keys.ToDictionary(n => n, n => Hash(Combine(raw, n))),
                restoreSeconds = restore, buildSeconds = built - restore, publicationSeconds = published - built,
                testSeconds = end - published, commandSeconds = end, verificationSeconds = clock.Elapsed.TotalSeconds - end,
                outcomes, executedTests = 9, signatures, files, nativePrerequisites = "shared declared source-native binaries",
                scope = "raw MSBuild graph and direct VSTest/app; SDK/packages and unchanged native/demo helpers prepared"
            }).AsObject();
            Write(Combine(results, "summary.json"), row);
            row.Remove("files");
            row.Remove("signatures");
            Console.WriteLine(row);
        }
        finally { Apply(raw, originals); }
    }
}
