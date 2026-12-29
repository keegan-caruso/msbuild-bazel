using System.Diagnostics;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace RulesMSBuild.ArtifactTools;

internal sealed record TestOptions(string Protocol, string? Settings = null, string FilterArgument = "", bool AllowEmpty = false, string? Runner = null, string[]? Adapters = null, bool Diagnostics = false, string[]? OutputDirectories = null, string? SettingsOutput = null, string? WorkingDirectory = null, string Coverage = "", Dictionary<string, string>? CoverageSources = null, string? CoverageCollector = null, int ExpectedExitCode = 0);

internal static class TestExecution
{
    internal static void Validate(TestOptions options)
    {
        _ = TestProtocol.For(options);
        _ = TestSharding.Configuration();

        if (options.Settings is not null && options.SettingsOutput is not null)
        {
            throw new InvalidDataException("Declare either test_settings or test_settings_output");
        }

        if (options.SettingsOutput is not null)
        {
            Staging.Safe(options.SettingsOutput);
        }

        if (options.WorkingDirectory is not null)
        {
            Staging.Safe(options.WorkingDirectory);
        }

        if (options.FilterArgument is not ("" or "--filter" or "--filter-query"))
        {
            throw new InvalidDataException("Unsupported MTP filter argument");
        }
    }

    internal static int Run(ProcessStartInfo start, TestOptions options, Runfiles runfiles, string stagingRoot)
    {
        var protocol = TestProtocol.For(options);
        var output = Environment.GetEnvironmentVariable("TEST_UNDECLARED_OUTPUTS_DIR") is { Length: > 0 } declared
            ? Path.GetFullPath(declared) : Path.Combine(stagingRoot, "test-results");
        Directory.CreateDirectory(output);
        var report = Path.Combine(output, "results.trx");
        var xml = Environment.GetEnvironmentVariable("XML_OUTPUT_FILE");
        var watch = Stopwatch.StartNew();
        var exitCode = 0;
        try
        {
            TestProtocolLaunch.PrepareOutputs(options, stagingRoot, output);
            var settings = options.SettingsOutput is not null
                ? Path.Combine(stagingRoot, Staging.Safe(options.SettingsOutput))
                : options.Settings is not null ? runfiles.Resolve(Staging.Safe(options.Settings)) : null;
            if (settings is not null && !File.Exists(settings))
            {
                throw new InvalidDataException("Missing declared test settings: " + settings);
            }

            protocol.Configure(start, options, runfiles, output, settings);
            var coverage = TestCoverage.Create(options, output);
            if (!TestSharding.Configure(start, options, stagingRoot, protocol))
            {
                coverage?.WriteEmpty();
                Write(xml, [], watch.Elapsed);
                return 0;
            }
            if (coverage is not null)
            {
                protocol.ConfigureCoverage(start);
            }
            exitCode = Execute(start, "Test run").ExitCode;
            var result = Report(report, xml, exitCode, options.AllowEmpty, protocol is MtpProtocol, watch.Elapsed);
            coverage?.Finish(empty: result.TestCount == 0);
            return result.ExitCode;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Test runner error: " + error.Message);
            Write(xml, [Error("runner", error.Message)], watch.Elapsed);
            return exitCode != 0 ? exitCode : 1;
        }
    }

    internal static (int ExitCode, string Output, string Error) Execute(ProcessStartInfo start, string operation, bool discovery = false) =>
        ProcessRunner.Execute(start, operation + " could not start", operation, TimeSpan.FromSeconds(5), discovery);

    private static XElement Error(string name, string message) => new("testcase", new XAttribute("name", name), new XAttribute("classname", "Bazel.TestRunner"), new XElement("error", new XAttribute("message", message), message));

    private static (int ExitCode, int TestCount) Report(string report, string? output, int exit, bool allowEmpty, bool mtp, TimeSpan elapsed)
    {
        using var reader = XmlReader.Create(report, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var document = XDocument.Load(reader);
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var root = document.Root;
        if (root?.Name != ns + "TestRun" || root.Element(ns + "ResultSummary") is null)
        {
            throw new InvalidDataException("Incomplete or invalid TRX report");
        }

        var definitions = root.Element(ns + "TestDefinitions")?.Elements(ns + "UnitTest").Where(e => e.Attribute("id") is not null).ToDictionary(e => (string)e.Attribute("id")!, e => (string?)e.Element(ns + "TestMethod")?.Attribute("className") ?? "") ?? [];
        var cases = new List<XElement>();
        if (root.Element(ns + "Results")?.Elements().Any(e => e.Name != ns + "UnitTestResult") == true)
        {
            throw new InvalidDataException("Unsupported TRX result type");
        }

        foreach (var result in root.Element(ns + "Results")?.Elements(ns + "UnitTestResult") ?? [])
        {
            var name = (string?)result.Attribute("testName") ?? throw new InvalidDataException("TRX result has no test name");
            var outcome = (string?)result.Attribute("outcome") ?? throw new InvalidDataException("TRX result has no outcome");
            var duration = (string?)result.Attribute("duration");
            var seconds = duration is null ? 0 : TimeSpan.Parse(duration, CultureInfo.InvariantCulture).TotalSeconds;
            var test = new XElement("testcase", new XAttribute("name", name), new XAttribute("classname", definitions.GetValueOrDefault((string?)result.Attribute("testId") ?? "", "")), new XAttribute("time", seconds.ToString("R", CultureInfo.InvariantCulture)));
            var details = result.Element(ns + "Output");
            var message = (string?)details?.Element(ns + "ErrorInfo")?.Element(ns + "Message") ?? outcome;
            var stack = (string?)details?.Element(ns + "ErrorInfo")?.Element(ns + "StackTrace") ?? "";
            if (outcome == "Failed")
            {
                test.Add(new XElement("failure", new XAttribute("message", message), message + "\n" + stack));
            }
            else if (outcome is "NotExecuted" or "Inconclusive")
            {
                test.Add(new XElement("skipped", new XAttribute("message", message)));
            }
            else if (outcome != "Passed")
            {
                test.Add(new XElement("error", new XAttribute("message", message), message + "\n" + stack));
            }

            foreach (var (source, target) in new[] { ("StdOut", "system-out"), ("StdErr", "system-err") })
            {
                if (details?.Element(ns + source) is { } stream)
                {
                    test.Add(new XElement(target, stream.Value));
                }
            }

            cases.Add(test);
        }
        var total = (string?)root.Element(ns + "ResultSummary")?.Element(ns + "Counters")?.Attribute("total");
        if (total is not null && (!int.TryParse(total, NumberStyles.None, CultureInfo.InvariantCulture, out var expected) || expected != cases.Count))
        {
            throw new InvalidDataException("Incomplete TRX report: result count disagrees with summary");
        }
        var testCount = cases.Count;
        // MTP reserves exit 8 for zero discovered tests. Only the explicit empty
        // policy plus a valid empty report may turn that particular exit into success.
        if (allowEmpty && mtp && exit == 8 && cases.Count == 0)
        {
            Write(output, cases, elapsed);
            return (0, testCount);
        }
        if (cases.Count == 0 && !allowEmpty)
        {
            cases.Add(Error("discovery", "No tests were found; set allow_empty_tests only for intentionally empty suites"));
        }

        var summary = root.Element(ns + "ResultSummary")!;
        var failed = cases.Any(c => c.Element("failure") is not null || c.Element("error") is not null);
        if (!failed && ((string?)summary.Attribute("outcome") is not ("Completed" or "Passed") || exit != 0))
        {
            cases.Add(Error("runner", "Test runner did not complete successfully (exit " + exit + ", outcome " + (string?)summary.Attribute("outcome") + ")"));
        }

        Write(output, cases, elapsed);
        var code = exit != 0 ? exit : cases.Any(c => c.Element("failure") is not null || c.Element("error") is not null) ? 1 : 0;
        return (code, testCount);
    }

    private static void Write(string? path, IEnumerable<XElement> results, TimeSpan elapsed)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var cases = results.ToArray();
        var suite = new XElement("testsuite", new XAttribute("name", Environment.GetEnvironmentVariable("TEST_TARGET") ?? "msbuild_test"), new XAttribute("tests", cases.Length), new XAttribute("failures", cases.Count(c => c.Element("failure") is not null)), new XAttribute("errors", cases.Count(c => c.Element("error") is not null)), new XAttribute("skipped", cases.Count(c => c.Element("skipped") is not null)), new XAttribute("time", elapsed.TotalSeconds.ToString("R", CultureInfo.InvariantCulture)), cases);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        new XDocument(new XElement("testsuites", suite)).Save(path);
    }
}
