public sealed class Coverage(Coverage.Reporter reporter) : ArtifactFixture, IClassFixture<Coverage.Reporter>
{
    // Real instrumentation runs separately. This reporter emits deterministic TRX and LCOV fixtures.
    public sealed class Reporter : ArtifactFixture
    {
        public string App { get; }

        public Reporter()
        {
            App = CompileReporter("Reporter", """
                var output = args[Array.IndexOf(args, "--results-directory") + 1];
                var count = Environment.GetEnvironmentVariable("LCOV_POLICY_TEST_COUNT") ?? "0";
                var results = count == "1" ? "<Results><UnitTestResult testName='policy' outcome='Passed'/></Results>" : "";
                File.WriteAllText(Path.Combine(output, "results.trx"),
                    "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'>" + results +
                    "<ResultSummary outcome='Completed'><Counters total='" + count + "'/></ResultSummary></TestRun>");
                File.Copy(Environment.GetEnvironmentVariable("LCOV_POLICY_FIXTURE")!, Path.Combine(output, "fixture.info"));
                """);
        }
    }

    private (string? Output, string Log) Report(string lcov, bool coverage = true, string collector = "coverlet",
        bool success = true, int testCount = 0, string[]? manifest = null, Dictionary<string, string>? sources = null)
    {
        Write("fixture.info", lcov);
        var manifestPath = manifest is null ? null : PathOf("coverage.manifest");
        if (manifest is not null)
            Write("coverage.manifest", string.Join("\n", manifest) + (manifest.Length == 0 ? "" : "\n"));
        var request = new
        {
            entry = "app", assembly = "Reporter", data = Array.Empty<object>(), runtimeHost = RuntimeHost,
            testOptions = new
            {
                protocol = "mtp", allowEmpty = true, coverage = collector,
                coverageSources = sources ?? new Dictionary<string, string> { ["Code.cs"] = "src/Code.cs" }
            }
        };
        var output = PathOf("coverage.dat");
        if (coverage)
            Write("coverage.dat", "stale report");
        var log = Invoke("test-protocol", request, success: success, env: new()
        {
            ["RULES_MSBUILD_RUNFILES"] = Manifest(("app", reporter.App), ("host", SDK)),
            ["LCOV_POLICY_FIXTURE"] = PathOf("fixture.info"),
            ["LCOV_POLICY_TEST_COUNT"] = testCount.ToString(),
            ["COVERAGE_OUTPUT_FILE"] = coverage ? output : null,
            ["COVERAGE_MANIFEST"] = manifestPath
        });
        return (File.Exists(output) ? Read("coverage.dat").ReplaceLineEndings("\n") : null, log);
    }

    [Fact]
    public void NormalizesOnlyDeclaredSources()
    {
        const string record = "SF:/_/workspace/Code.cs\nDA:2,3\nend_of_record\n\n";
        const string ignored = "SF:/ambient/Host.cs\nDA:8,9\nend_of_record\n";
        Assert.Equal("SF:src/Code.cs\nDA:2,3\nend_of_record\n", Report(ignored + record).Output);
    }

    [Fact]
    public void RejectsIncompleteOrUninstrumentedRecords()
    {
        foreach (var (record, error) in new[]
        {
            ("SF:/_/workspace/Code.cs\nDA:2,3\n", "Incomplete LCOV"),
            ("SF:/_/workspace/Code.cs\nend_of_record\n", "no instrumented lines"),
            ("SF:/_/workspace/Code.cs\nDA:2,-1\nend_of_record\n", "Invalid LCOV line counter")
        })
        {
            var (output, log) = Report(record, success: false);
            Assert.Contains(error, log);
            Assert.Equal("", output);
        }
    }

    [Fact]
    public void MissingCoverageIsAllowedOnlyForEmptyResults()
    {
        Assert.Equal("", Report("").Output);
        var (output, log) = Report("", testCount: 1, success: false);
        Assert.Equal("", output);
        Assert.Contains("no LCOV coverage for declared graph sources", log);
    }

    [Fact]
    public void RequiresDeclaredCollectorConfiguration() =>
        Assert.Contains("requires test_coverage", Report("", collector: "", success: false).Log);

    [Fact]
    public void OrdinaryTestDoesNotCollectCoverage() => Assert.Null(Report("unparsed fixture", coverage: false).Output);

    [Fact]
    public void FiltersRecordsUsingCoverageManifest()
    {
        var sources = new Dictionary<string, string>
        {
            ["Lib/Lib.cs"] = "Lib/Lib.cs",
            ["App/App.cs"] = "App/App.cs"
        };
        const string lcov = "SF:/_/workspace/Lib/Lib.cs\nDA:1,1\nend_of_record\nSF:/_/workspace/App/App.cs\nDA:2,1\nend_of_record\n";
        Assert.Equal("SF:Lib/Lib.cs\nDA:1,1\nend_of_record\n",
            Report(lcov, testCount: 1, manifest: ["Lib/Lib.cs"], sources: sources).Output);
        Assert.Equal("",
            Report(lcov, testCount: 1, manifest: ["Other/Other.cs"], sources: sources).Output);
    }
}
