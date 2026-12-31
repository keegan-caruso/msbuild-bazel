internal static partial class Program
{
    static JsonObject Scenario(JsonObject contract, string slice, string? editCase)
    {
        var file = slice switch
        {
            "collections" => "runtime_collections_edit.json",
            "loaded-common" or "pipelines-tests" => "runtime_loaded_common_edit.json",
            "runtime-suites" => "runtime_source_host_edit.json",
            _ => throw new ArgumentException("Unknown slice: " + slice),
        };
        var mutation = Read(Combine(Upstream, file));
        if (slice == "pipelines-tests")
        {
            mutation["compiled"] = 38;
            mutation["expectedMisses"] = new JsonObject { ["body"] = 6, ["api"] = 11 };
            mutation["entries"] = new JsonArray("src/libraries/System.IO.Pipelines/tests/System.IO.Pipelines.Tests.csproj");
        }
        if (editCase != null)
        {
            var edit = Read(editCase);
            Require(slice == "runtime-suites" && edit.Select(p => p.Key).ToHashSet().SetEquals(
                ["implementation", "reference", "implDll", "refDll", "bodyAnchor", "implementationAnchor", "referenceAnchor", "expectedMisses"]),
                "Unexpected edit descriptor");
            foreach (var (key, value) in edit) mutation[key] = value?.DeepClone();
        }
        var declared = contract.Strings("SharedInputs").Concat(Nodes(contract).SelectMany(n => n.Node.Strings("Inputs"))).ToHashSet();
        Require(declared.Contains(mutation.Text("implementation")) && declared.Contains(mutation.Text("reference")) &&
            Nodes(contract).Count(n => Compiled(n.Node)) == (int)mutation["compiled"]! &&
            Entries(contract).SequenceEqual(mutation.Strings("entries")), "Unexpected configured compilation scope or roots");
        return mutation;
    }

    sealed record Baseline(string Raw, double? Expansion = null, object? Continuation = null, object? Qualified = null);
    static Baseline PrepareBaseline(ParsedOptions args, string root, string results, JsonObject contract, JsonObject mutation,
        string slice, int samples, int memoryGiB)
    {
        var continued = args.Get("--continue-api-from");
        var qualified = args.Get("--qualified-raw-results");
        Require((continued == null || qualified == null) && (slice != "runtime-suites" || qualified != null) &&
            (!args.Has("--cold-build") || continued == null && qualified == null) &&
            (!args.Has("--body-only") || qualified != null) && (!args.Has("--reference-bindings") || qualified != null) &&
            (!args.Has("--diagnostics-only") || continued != null && args.Has("--diagnostics")), "Incompatible benchmark options");
        var raw = Combine(results, "raw-workspace");
        if (continued == null && qualified == null)
        {
            CopyTree(root, raw, ".nuget", ".cache", ".cli");
            return new Baseline(raw, Expansion: ExpandRaw(raw));
        }
        var prior = Absolute(continued ?? qualified!);
        Separate(prior, results);
        var priorRaw = Combine(prior, "raw-workspace");
        var priorContract = Combine(priorRaw, GraphContract);
        var summaryPath = Combine(prior, "summary.json");
        var references = args.Get("--reference-bindings") is string file ? Read(file) : null;
        JsonObject? summary = null;
        if (qualified != null && File.Exists(Combine(prior, "binplace.json")))
            Products.Validate(contract, prior, references);
        else
        {
            Require(slice != "runtime-suites" && references == null, "Expected a qualified raw inventory");
            summary = Read(summaryPath);
            Require(summary.Text("slice") == slice && JsonNode.DeepEquals(summary["entries"], mutation["entries"]) &&
                summary.Text("sdkVersion") == contract.Text("SdkVersion") && summary.Text("bazelVersion") == Version &&
                (int)summary["cpus"]! == 4 && (int)summary["memoryGiB"]! == memoryGiB &&
                JsonNode.DeepEquals(summary["graphProjects"], mutation["compiled"]), "Prior scorecard scope differs");
            var rows = summary["rows"]!.AsArray().Cast<JsonObject>();
            if (qualified != null) Require(rows.Any(row => row.Text("case") == "api-summary"), "Require completed edit parity");
            else
            {
                foreach (var kind in new[] { "no-op", "body" })
                {
                    var indices = rows.Where(row => row.Text("case") == kind).Select(row => (int)row["sample"]!).Order();
                    Require(indices.SequenceEqual(Enumerable.Range(0, samples)) && rows.Count(row => row.Text("case") == kind + "-summary") == 1,
                        "Incomplete prior samples: " + kind);
                }
                Require(args.Has("--diagnostics-only") || !rows.Any(row => row.Text("case") is "api" or "api-summary" or "forced-rebuild"),
                    "Do not overwrite completed remaining cases");
            }
        }
        var contractSha256 = Digest(Combine(root, GraphContract));
        var rawContractSha256 = Digest(priorContract);
        Require(Entries(contract).Length > 1 && File.Exists(Combine(priorRaw, ".qualification/Raw.dll")), "Missing multi-root raw driver");
        if (continued != null)
        {
            Require(contractSha256 == rawContractSha256, "Continued raw contract differs");
            CopyTree(priorRaw, raw, ".cache", ".cli");
            return new Baseline(raw, Continuation: new
            {
                priorResults = prior, priorSummarySha256 = Digest(summaryPath), priorHarnessSha256 = summary!.Text("harnessSha256"),
                interpretation = "copied raw outputs and packages, refreshed offline Restore and graph baseline before scoring",
            });
        }
        var previous = Read(priorContract);
        var candidate = contract.DeepClone().AsObject();
        if (references != null) Products.Normalize(candidate, previous, references);
        Require(JsonNode.DeepEquals(previous, candidate), "Qualified raw contract differs");
        return new Baseline(priorRaw, Qualified: new
        {
            priorResults = prior, rawContractSha256, contractSha256,
            interpretation = "qualified raw outputs; cache seed/restoration excluded from scored edits",
        });
    }

    static double Median(double[] samples)
    {
        var middle = samples.Length / 2;
        return (samples[middle] + samples[^(middle + 1)]) / 2;
    }

    static int ActionCount(JsonNode summary, string mnemonic) => summary["actionData"]?.AsArray()
        .Where(n => n!.Text("mnemonic") == mnemonic).Sum(n => int.Parse(n!["actionsExecuted"]?.ToString() ?? "0")) ?? 0;

    static void ValidateActions(string label, JsonNode summary, bool? expected, bool restore)
    {
        var actions = ActionCount(summary, "MSBuildGraph");
        var preparations = ActionCount(summary, "MSBuildGraphRestore");
        Require(expected == null ? actions is 0 or 1 : actions == (expected.Value ? 1 : 0), "Unexpected graph action count: " + label);
        bool valid = label switch
        {
            "graph-seed" => preparations == (restore ? 1 : 0),
            "continued-graph-baseline" => preparations is 0 or 1,
            _ => preparations == 0 || label.Contains("diagnostic") && !label.EndsWith("-diagnostic-graph", StringComparison.Ordinal),
        };
        Require(valid, "Unexpected preparation count: " + label);
    }

    static void VerifyCompilerCalls(JsonArray raw, JsonArray graph)
    {
        static string Key(JsonNode? n) => string.Join('|', n!.Text("project"), n!.Text("framework"), n!.Text("task"));
        var counts = graph.GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
        foreach (var group in raw.GroupBy(Key))
            Require(counts.GetValueOrDefault(group.Key) >= group.Count(), "Raw compiler not represented in graph: " + group.Key);
    }
}
