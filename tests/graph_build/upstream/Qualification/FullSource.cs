using static RuntimePins;

internal static partial class Program
{
    static void FullSource(ParsedOptions options)
    {
        var args = options.Arguments(3);
        var root = Absolute(args[1]);
        var results = Absolute(args[2]);
        var prepare = options.Has("--prepare-only");
        var inventoryOnly = options.Has("--inventory-only");
        Require(!prepare || !inventoryOnly, "Choose one preparation mode");
        LinuxArm64();
        Separate(root, results);
        var expected = Combine(root, "bazel-bin/graph.graph/workspace");
        Require(prepare || inventoryOnly || Directory.Exists(expected), "Run qualify first");
        var raw = ExtractSource(args[0], results, "raw-workspace");
        CopyTree(Combine(root, ".package-source"), Combine(raw, ".package-source"));
        var contract = Read(Combine(root, GraphContract));
        var declared = SourceInputs(contract);
        declared.UnionWith(contract["Restore"]!.Strings("Inputs"));
        if (contract["DefinitionDigests"] is JsonObject digests) declared.UnionWith(digests.Select(p => p.Key));
        Dictionary<string, string> retained = [];
        List<string> missing = [];
        var manifest = Combine(root, "nuget.lock.json");
        if (File.Exists(manifest))
        {
            File.Copy(manifest, Combine(raw, GetFileName(manifest)), true);
            foreach (var name in Read(manifest).Strings("lockFiles"))
            {
                Require(!IsPathRooted(name) && !name.Split('/').Contains("..") && Within(raw, Absolute(Combine(raw, name))), "Invalid lock: " + name);
                if (!File.Exists(Combine(root, name)))
                {
                    Require(options.Has("--bootstrap-unused-locks") && !declared.Contains(name), "Missing declared lock: " + name);
                    missing.Add(name);
                    continue;
                }
                var input = LocalFile(root, name);
                retained.Add(name, Digest(input));
                Directory.CreateDirectory(GetDirectoryName(Combine(raw, name))!);
                File.Copy(input, Combine(raw, name), true);
            }
        }
        Write(Combine(raw, GraphContract), contract);
        var packageExpansionSeconds = ExpandRaw(raw);
        var host = new RawBuild(raw, Directory.CreateDirectory(Combine(results, "scratch")).FullName, contract);
        File.WriteAllText(host.ConfigPath, Config);
        void Execute(ProcessStartInfo info, string name) => Run(EnvironmentFor(info), Combine(results, name + ".log"));
        var driver = Combine(results, "driver");
        Execute(Driver(driver, Repo), "driver-build");
        CopyTree(Combine(driver, "bin/Release/net11.0"), Combine(raw, ".qualification"));
        if (missing.Count != 0)
        {
            Execute(host.Graph("restore-unlocked", GetFileName(host.ConfigPath)), "bootstrap-unused-locks");
            Require(retained.All(p => Digest(Combine(raw, p.Key)) == p.Value), "Declared lock changed during offline bootstrap");
            Write(Combine(results, "reconstructed-locks.json"), new
            {
                scope = "unscored offline setup; every retained lock remained byte-identical", retained = retained.Count,
                reconstructed = missing.ToDictionary(name => name, name => Digest(Combine(raw, name))),
            });
        }
        var entries = Entries(contract);
        for (int i = 0; i < entries.Length; ++i) Execute(host.Restore(entries[i], false), "restore-" + i);
        if (prepare)
        {
            Console.WriteLine("PASS: full source, raw graph driver and declared packages prepared; no Build or timing qualification");
            return;
        }
        Execute(host.Graph("build"), "raw-build");
        var configuredNodes = Nodes(contract).Count();
        if (inventoryOnly)
        {
            Execute(host.Graph("binplace", Combine(raw, ".qualification/binplace.json")), "binplace");
            var destination = Combine(results, "binplace.json");
            File.Copy(Combine(raw, ".qualification/binplace.json"), destination);
            var inventory = Read(destination);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                commit = Commit, sourceSha256 = SourceSha256, configuredNodes, projects = contract["Projects"]!.AsObject().Count,
                producerConfigurations = inventory.Sum(p => p.Value!.AsObject().Count),
                sharedFiles = inventory.Sum(p => p.Value!.AsObject().Sum(pair => pair.Value!.AsArray().Count)),
                scope = "raw Build and SDK BinPlace ownership; not graph parity or scored timing",
            }));
            return;
        }
        var graph = Products.Capture(expected, contract);
        var control = Products.Capture(raw, contract);
        var differences = Differences(graph, control);
        var report = new
        {
            commit = Commit, sourceSha256 = SourceSha256, entries, configuredNodes,
            compilationNodes = Nodes(contract).Count(pair => Compiled(pair.Node)),
            comparedDllPdbResourceFiles = graph.Count, differences, observedFileModes = ModeCounts(graph, control),
            packageExpansionSeconds, scope = "full upstream source; compiled-product byte parity, not scored timing",
        };
        Write(Combine(results, "summary.json"), report);
        Require(graph.Count > 0 && differences.Count == 0, "Full-source byte parity failed; inspect summary.json");
        Console.WriteLine(JsonSerializer.Serialize(report));
    }
}
