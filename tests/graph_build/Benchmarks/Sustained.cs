using System.Runtime.InteropServices;
using System.Xml.Linq;

internal sealed partial class Qualification
{
    private void Sustained(Options options)
    {
        string revision = options.Required("revision");
        int samples = options.Positive("samples") ?? 5, timeout = options.Positive("timeout") ?? 180;
        Require(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64, "Requires the qualified Linux ARM64 guest");
        Require(samples >= 5, "Use at least five samples and a positive timeout");
        string folder = Absolute(options.Paths(1)[0]);
        Require(!Within(Rules, folder) && !Within(folder, Rules), "Use a fresh directory outside the rules checkout");
        Fresh(folder);
        string work = Combine(folder, "consumer"), reports = Directory.CreateDirectory(Combine(folder, "reports")).FullName,
            output = Combine(folder, "bazel");
        CopyTree(Combine(Rules, "examples/catalog-web"), work);
        string module = Combine(work, "MODULE.bazel"), build = Combine(work, "BUILD.bazel"), mapping = Combine(work, "mappings.json");
        File.WriteAllText(module, ReplaceAnchor(File.ReadAllText(module), "path = \"../msbuild-bazel\"", "path = " + Literal(Rules), true));
        string template = File.ReadAllText(Combine(Rules, "tests/integration/catalog-web.bazel.in"));
        int split = template.IndexOf("load(\":graph.generated.bzl\"", StringComparison.Ordinal);
        Require(split >= 0, "Missing generated graph load");
        File.WriteAllText(build, template[..split]);
        var mappings = Read(mapping);
        mappings["projectDefaults"]!["preparedRestore"] = true;
        Write(mapping, mappings);
        string framework = XDocument.Load(Combine(work, "Directory.Build.props")).Descendants("TargetFramework").Single().Value;
        var metadata = new
        {
            revision, workload = "catalog-web: five projects, Razor/API, JSON data, packages/analyzer", platform = RuntimeInformation.OSDescription,
            architecture = "aarch64", sdk = (string)Read(Combine(work, "global.json"))["sdk"]!["version"]!, targetFramework = framework,
            onlineCpus = Environment.ProcessorCount, samplesPerCase = samples, timingScope = "Bazel command including app smoke execution where applicable",
            memoryScope = "whole guest, sampled; RSS sums double-count shared pages",
            diskScope = "owned consumer/output-base allocated blocks at command boundaries; includes SDK/repository expansions under output base; excludes external image/preinstalled tools and other host state",
            publishState = "first Publish initializes that target; subsequent observations use the same output base", sourceProduction = false,
        };
        Write(Combine(reports, "metadata.json"), metadata);
        List<JsonObject> rows = [];
        string[] startup = ["--ignore_all_rc_files", "--output_base=" + output];
        JsonObject Invoke(string label, string verb, string[] targets, string[]? extra = null, string? expected = null)
        {
            long before = AllocatedBytes(work, output), begin = Stopwatch.GetTimestamp();
            string? failure = null;
            var memory = new GuestMemory();
            try
            {
                var command = Command(Rules, work, [.. startup, verb, .. targets, "--jobs=2", "--local_test_jobs=1", "--remote_cache=", "--disk_cache=", "--noshow_progress", .. extra ?? []]);
                var result = MeasuredCommand(command, Combine(reports, label + ".log"), timeout);
                Require(result.Status == 0, label + " exited " + result.Status);
                Require(expected == null || File.ReadAllText(Combine(reports, label + ".log")).Contains(expected, StringComparison.Ordinal), label);
            }
            catch (Exception error) { failure = error.GetType().Name + ": " + error.Message; throw; }
            finally
            {
                memory.Dispose();
                var row = JsonSerializer.SerializeToNode(new
                {
                    label, wallSeconds = Stopwatch.GetElapsedTime(begin).TotalSeconds, failure, allocatedBeforeBytes = before,
                    allocatedAfterBytes = AllocatedBytes(work, output), memory = memory.Summary(),
                })!.AsObject();
                Write(Combine(reports, label + ".resources.json"), new { summary = row, memory.samples });
                rows.Add(row);
                Write(Combine(reports, "rows.json"), rows);
            }
            return rows[^1];
        }
        try
        {
            Invoke("bootstrap-sync", "run", ["//:sync"]);
            File.WriteAllText(build, template);
            Invoke("bootstrap-check", "run", ["//:sync"], ["--", "--check"]);
            Invoke("seed", "run", ["//:app"], ["--", "--smoke"], "HTTP: warehouse-v1");
            string reference = Combine(work, $"bazel-bin/build.graph/workspace/Data/obj/Release/{framework}/ref/Data.dll");
            string seedReference = Digest(reference), source = Combine(work, "Data/CatalogStore.cs"), original = File.ReadAllText(source);
            foreach (string kind in new[] { "body", "api" })
            {
                for (int index = 0; index < samples; index++)
                {
                    string value = $"warehouse-{kind}-{index}";
                    string text = ReplaceAnchor(original, "warehouse-v1", value, true);
                    if (kind == "api") text = text.Replace("    public static string Revision()", $"    public static int Added{index}() => {index};\n    public static string Revision()", StringComparison.Ordinal);
                    File.WriteAllText(source, text);
                    var row = Invoke($"{kind}-{index}", "run", ["//:app"], ["--", "--smoke"], "HTTP: " + value);
                    var report = Read(Combine(work, "bazel-bin/build.graph/report.json"));
                    Require((int)report["evaluatedProjects"]! == 5, Literal(report));
                    row["graph"] = report;
                    string hash = Digest(reference);
                    row["referenceSha256"] = hash;
                    Require((hash == seedReference) == (kind == "body"), Literal(row));
                    Invoke($"{kind}-{index}-tests", "test", ["//:tests", "//:web_test"], ["--nocache_test_results", "--test_output=all"], "UNIT: " + value);
                    if (kind == "body")
                    {
                        Invoke($"publish-{index}", "run", ["//:published_app"], ["--", "--smoke"], "HTTP: " + value);
                        Invoke($"publish-{index}-tests", "test", ["//:published_test"], ["--nocache_test_results", "--test_output=errors"]);
                    }
                }
            }
            var distributions = new[] { "body", "api", "publish" }.ToDictionary(kind => kind, kind => Percentiles(rows.Where(row =>
                ((string)row["label"]!).StartsWith(kind + "-", StringComparison.Ordinal) && !((string)row["label"]!).EndsWith("-tests", StringComparison.Ordinal))
                .Select(row => (double)row["wallSeconds"]!).ToArray()));
            Write(Combine(reports, "summary.json"), new
            {
                metadata, distributions, rows, budgetDecision = "No production budget change from one application; source-production sustained qualification remains separate",
            });
            Print(distributions);
        }
        finally { Run(work, [.. startup, "shutdown"], seconds: 30, success: null); }
    }
}
