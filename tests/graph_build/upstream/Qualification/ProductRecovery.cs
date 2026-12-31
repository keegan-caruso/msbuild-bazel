using System.Text.RegularExpressions;

internal static partial class Program
{
    static readonly string[] SyncFiles = ["BUILD.bazel", "MODULE.bazel", "MODULE.bazel.lock", GraphContract, Generated];
    static readonly string[] ProductFiles = [
        "nuget.lock.json", "runtime-product.json", "runtime_product.bzl",
        "verifier/contract.json", "verifier/Program.cs", "verifier/Verify.csproj", "verifier/test.sh",
        "source_repository.bzl", "LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT", "app/contract.json",
        "native/driver-contract.json", "native/BUILD.bazel", "native/native_action.bzl", "native/native_inputs.bzl",
        "native/coreclr.sh", "native/libraries.sh", "native/host.sh", "libraries/BUILD.bazel", "host/BUILD.bazel",
    ];

    static void ProductRecovery(Options options)
    {
        var args = options.Arguments(3);
        var root = Absolute(args[1]);
        var output = Absolute(args[2]);
        switch (args[0])
        {
            case "close": Publish(root, output, DeclaredInputs(root)); break;
            case "close-sync":
                var query = SyncQuery(root, options["--preparation-base"]);
                Publish(root, output, SyncInputs(Output(query)));
                break;
            case "seed": Write(output, CaptureProduct(root)); break;
            case "check": CheckProduct(root, Read(options["--seed"]), RecoveryTools.GraphActions(options["--actions"]).ToList(), output); break;
            default: throw new ArgumentException("Expected close, close-sync, seed or check");
        }
    }

    static ProcessStartInfo SyncQuery(string root, string queryBase) =>
        Bazel(root, ["--batch", "--nosystem_rc", "--nohome_rc", "--noworkspace_rc",
            "--output_base=" + queryBase + "-handoff-" + GetFileName(root),
            "query", "labels(srcs, //:sync)", "--output=label", "--noshow_progress"]);

    static HashSet<string> SyncInputs(string labels)
    {
        HashSet<string> inputs = [];
        foreach (var label in labels.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = label.Split(':', 2);
            Require(parts.Length == 2 && parts[0] is "//" or "@@//" or "@@_main//" && parts[1] != "",
                "Expected a local sync input: " + label);
            inputs.Add(parts[1]);
        }
        Require(inputs.Count != 0, "Preparation recovery requires an explicit authored snapshot");
        inputs.UnionWith(SyncFiles);
        return inputs;
    }

    static HashSet<string> DeclaredInputs(string root)
    {
        var contract = Read(Combine(root, GraphContract));
        HashSet<string> inputs = [.. SyncFiles, .. ProductFiles, .. contract.Strings("SharedInputs")];
        if (contract["DefinitionDigests"] is JsonObject definitions) inputs.UnionWith(definitions.Select(p => p.Key));
        if (contract["Restore"] is JsonObject restore) inputs.UnionWith(restore.Strings("Inputs"));
        foreach (var (_, node) in Nodes(contract)) inputs.UnionWith(node.Strings("Inputs"));
        foreach (var file in new[] { "app/contract.json", "native/driver-contract.json" })
        {
            var extra = Read(Combine(root, file));
            foreach (var path in extra.Strings("SharedInputs").Concat(Nodes(extra).SelectMany(pair => pair.Node.Strings("Inputs"))))
                inputs.Add(GetDirectoryName(file) + "/" + path);
        }
        List<string> excluded = [".nuget/", ".graph-tools/"];
        if (contract["InputTrees"] is JsonObject trees) excluded.AddRange(trees.Select(p => p.Key + "/"));
        inputs.RemoveWhere(name => excluded.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)));
        return inputs;
    }

    static string LocalFile(string root, string name)
    {
        var error = "Expected an independent workspace file: " + name;
        Require(!IsPathRooted(name) && !name.Contains('\\'), error);
        var path = root;
        foreach (var segment in name.Split('/'))
        {
            Require(segment is not ("" or "." or ".."), error);
            path = Combine(path, segment);
            Require(new FileInfo(path).LinkTarget == null, error);
        }
        Require(File.Exists(path), error);
        return path;
    }

    static void Publish(string root, string output, HashSet<string> inputs)
    {
        Fresh(output);
        Require(!Within(root, output), "Use a fresh closure outside the producer workspace");
        var files = inputs.Order(StringComparer.Ordinal).ToDictionary(s => s, s => LocalFile(root, s));
        foreach (var (name, source) in files)
        {
            var target = Combine(output, name);
            Directory.CreateDirectory(GetDirectoryName(target)!);
            File.Copy(source, target);
        }
        var module = Combine(output, "MODULE.bazel");
        var text = Regex.Replace(File.ReadAllText(module), @"local_path_override\(module_name=""rules_msbuild"",path=""[^""]+""\)",
            "local_path_override(module_name=\"rules_msbuild\",path=\"../rules\")");
        File.WriteAllText(module, Regex.Replace(text, @"""file:[^""]+"",\s*", ""));
        Write(Combine(output, "recovery-inputs.json"), files.Keys.ToDictionary(name => name, name => Products.Fingerprint(Combine(output, name))));
        Console.WriteLine($"Closed {files.Count} declared inputs; no build outputs or local caches");
    }

    static JsonObject CaptureProduct(string root)
    {
        var tree = Combine(root, "bazel-bin/app_source_runtime.layout");
        return JsonSerializer.SerializeToNode(new
        {
            machine = Dns.GetHostName(), workspace = root, contractSha256 = Digest(Combine(root, GraphContract)),
            archiveSha256 = Digest(Combine(root, "bazel-bin/runtime_package.tar.gz")),
            files = Directory.EnumerateFiles(tree, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                .ToDictionary(path => GetRelativePath(tree, path), Products.Fingerprint),
        })!.AsObject();
    }

    static bool RemoteHit(JsonNode row) => row.Flag("cacheHit") && row.Text("runner") == "remote cache hit";
    static void CheckSeed(string root, JsonObject seed)
    {
        Require(seed.Text("machine") != Dns.GetHostName() && seed.Text("workspace") != root,
            "Require an independent, relocated consumer with the producer stopped");
        Require(seed.Text("contractSha256") == Digest(Combine(root, GraphContract)), "Contract differs from producer");
    }

    static void CheckProduct(string root, JsonObject seed, List<JsonObject> rows, string output)
    {
        CheckSeed(root, seed);
        var current = CaptureProduct(root);
        foreach (var key in new[] { "archiveSha256", "files" })
            Require(JsonNode.DeepEquals(current[key], seed[key]), "Recovered product differs from producer: " + key);
        VerifyProductActions(rows);
        current["actions"] = JsonSerializer.SerializeToNode(rows.Select(row => new
        {
            mnemonic = row.Text("mnemonic"), cacheHit = row.Flag("cacheHit"), runner = row.Text("runner"),
        }));
        current["scope"] = "Independent Bazel action recovery; run app_test/runtime_test with --nocache_test_results separately";
        Write(output, current);
        Console.WriteLine("PASS: independent graph/Restore/native recovery; runtime bytes, modes and archive match");
    }
}
