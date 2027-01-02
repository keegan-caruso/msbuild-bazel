using System.Xml.Linq;

internal sealed partial class Scenario
{
    private void Protocols(bool sharding)
    {
        void RunMode(string protocol, bool coverage)
        {
            ProtocolFixture(protocol == "mtp", coverage);
            PackageSync();
            Append(BuildFile, """
                load(":graph.generated.bzl","app_graph")
                app_graph(name="graph")

                """ + ProtocolTargets(protocol == "mtp", coverage));
            if (sharding) ShardTests(protocol, coverage);
            else ProtocolTests(protocol);
        }

        foreach (string protocol in new[] { "mtp", "vstest" })
        {
            if (protocol == "vstest") ClearFixture(keepModule: true);
            RunMode(protocol, coverage: false);
            if (sharding) RunMode(protocol, coverage: true);
        }
    }

    private void ProtocolFixture(bool mtp, bool coverage)
    {
        string directory = mtp ? "Mtp" : "Vstest/Xunit";
        string project = directory + (mtp ? "/Mtp.csproj" : "/Xunit.csproj");
        var packages = mtp
            ? new Dictionary<string, string> { ["xunit.v3.mtp-v2"] = "4.0.4", ["Microsoft.Testing.Extensions.TrxReport"] = "2.5.3" }
            : new Dictionary<string, string>
            {
                ["Microsoft.NET.Test.Sdk"] = "18.13.0", ["Microsoft.TestPlatform.CLI"] = "18.13.0",
                ["xunit"] = "2.9.3", ["xunit.runner.visualstudio"] = "4.0.2"
            };
        if (coverage) packages.Add(mtp ? "coverlet.MTP" : "coverlet.collector", "10.1.1");
        string properties = mtp ? Exe + "<UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>" :
            "<IsTestProject>true</IsTestProject><AssemblyName>Xunit.Tests</AssemblyName>";
        string References(bool tools) => string.Concat(packages.Where(p => tools || p.Key is not ("Microsoft.TestPlatform.CLI" or "xunit.runner.visualstudio"))
            .Select(p => $"""<PackageReference Include="{p.Key}" Version="{p.Value}" />"""));
        string cache = Scratch + "/packages";
        string pin = Scratch + "/lock-" + directory.Replace('/', '-');
        WriteProject(pin + "/Lock.csproj", properties, "<ItemGroup>" + References(true) + "</ItemGroup>");
        Write(pin + "/NuGet.Config", FeedXml);
        Run(HostDotnet, "restore", pin + "/Lock.csproj", "--packages", cache, "-p:NuGetAudit=false");
        Write("packages/BUILD.bazel", "load(\"@rules_msbuild//msbuild:defs.bzl\",\"msbuild_nuget_package\")\n");
        foreach (var (id, record) in Json(pin + "/obj/project.assets.json")["targets"]!["net11.0"]!.AsObject())
        {
            var parts = id.Split('/');
            string label = parts[0].ToLowerInvariant(), version = parts[1], archive = $"{label}.{version}.nupkg";
            string path = "packages/" + archive;
            Copy($"{cache}/{label}/{version}/{archive}", path);
            var deps = record!["dependencies"]?.AsObject().Select(d => ":" + d.Key.ToLowerInvariant()) ?? [];
            string attributes = $""",deps={JsonSerializer.Serialize(deps)},visibility=["//:__pkg__"]""";
            Append("packages/BUILD.bazel", NugetArchive(label, parts[0], version, path, attributes, local: true) + "\n");
        }
        WriteProject("Dependency/Dependency.csproj");
        Write("Dependency/Code.cs", "public static class Dependency {\n public static int Value => 1;\n public static int NeverCalled() => 7;\n}\n");
        WriteProject(project, properties, $"""
            <ItemGroup>{References(false)}
              <ProjectReference Include="{Path.GetRelativePath(directory, "Dependency/Dependency.csproj")}" />
            </ItemGroup>
            """);
        if (!mtp)
        {
            Write(directory + "/input.txt", "declared");
            Write(directory + "/settings.runsettings", """
                <RunSettings><RunConfiguration><DotNetHostPath>/must-not-use-this-host/dotnet</DotNetHostPath><EnvironmentVariables><FROM_SETTINGS>declared</FROM_SETTINGS></EnvironmentVariables></RunConfiguration></RunSettings>
                """);
        }
        string checks = mtp ? """
            Console.WriteLine("live-test-output");
            File.WriteAllText("logs/output.txt", "declared test output");
            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("TEST_UNDECLARED_OUTPUTS_DIR")!, "attachment.txt"), "retained attachment");
            """ : """
            Assert.Equal("tests", Path.GetFileName(Directory.GetCurrentDirectory()));
            Assert.Equal("declared", File.ReadAllText("input.txt"));
            File.WriteAllText("logs/result.txt", "retained");
            """;
        Write(directory + "/Tests.cs", $$"""
            using System; using System.IO; using Xunit;
            public class Tests {
                [Fact] public void Passes() {
                    Assert.Equal(1, Dependency.Value);
                    Assert.True(Environment.GetEnvironmentVariable("CASE") != "fail", "intentional assertion failure");
                    {{checks}}
                }
                [Theory] [InlineData(1)] [InlineData(2)] public void Parameterized(int n) { Assert.True(n>0); }
                [Fact(Skip="intentional skip")] public void Skipped() { }
            }
            """);
        Write("mapping.json", """{"projectDefaults":{"referenceBoundary":true}}""");
        Write(BuildFile, $"""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_sync", "msbuild_package_lock","msbuild_graph_test")
            msbuild_package_lock(name="packages",packages={JsonSerializer.Serialize(packages.Keys.Select(k => "//packages:" + k.ToLowerInvariant()))})
            msbuild_sync(name="sync",mappings="mapping.json",package_lock=":packages",projects=["{project}"])

            """);
    }

    private static string ProtocolTargets(bool mtp, bool coverage)
    {
        string tests = mtp ? """
            msbuild_graph_test(name="tests",graph=":graph",project="Mtp/Mtp.csproj",test_protocol="mtp",test_output_dirs=["logs"],test_filter_argument="--filter-query")
            """ : """
            msbuild_graph_test(name="tests",graph=":graph",project="Vstest/Xunit/Xunit.csproj",test_protocol="vstest",test_runner={"//packages:microsoft.testplatform.cli":"contentFiles/any/net10.0/vstest.console.dll"},test_adapters={"//packages:xunit.runner.visualstudio":"build/net8.0"},test_settings="Vstest/Xunit/settings.runsettings",test_working_directory="tests",data_paths={"Vstest/Xunit/input.txt":"tests/input.txt"},test_output_dirs=["tests/logs"])
            """;
        if (!coverage) return tests;
        tests = tests.Replace("name=\"tests\",", "name=\"tests\",test_coverage=\"coverlet\",");
        return mtp ? tests : tests.Replace(
            "test_adapters={\"//packages:xunit.runner.visualstudio\":\"build/net8.0\"}",
            "test_adapters={\"//packages:xunit.runner.visualstudio\":\"build/net8.0\"},test_coverage_collector={\"//packages:coverlet.collector\":\"build/netstandard2.0\"}");
    }

    private const string TestLogs = "bazel-testlogs/tests";
    private static string Filter(string protocol, string name) =>
        "--test_filter=" + (protocol == "mtp" ? "/*/*/Tests/" : "FullyQualifiedName~") + name;

    private void ProtocolTests(string protocol)
    {
        XDocument Test(bool success, int? cases, params string[] flags)
        {
            Nested(["test", "//:tests", "--test_output=errors", .. flags], failure: !success);
            var report = XDocument.Load(TestLogs + "/test.xml");
            if (cases != null) Check(report.Descendants("testcase").Count() == cases, report.ToString());
            return report;
        }
        Check(Test(true, 4).Descendants("skipped").Count() == 1, "Expected one skipped test");
        string output = TestLogs + "/test.outputs/files/" + (protocol == "mtp" ? "logs/output.txt" : "tests/logs/result.txt");
        Check(File.Exists(output), output);
        Check(Test(false, 4, "--test_env=CASE=fail").Descendants("failure").Count() == 1, "Expected one failure");
        Test(true, 1, Filter(protocol, "Passes"));
        Test(false, null, Filter(protocol, "Absent"));
        Test(true, 4);
        const string reference = GraphWorkspace + "/Dependency/obj/Release/net11.0/ref/Dependency.dll";
        BuildGraphWorkspace();
        string original = Hash(reference);
        Replace("Dependency/Code.cs", "=> 1;", "=> 2;");
        Check(Test(false, 4).Descendants("failure").Count() == 1, "Dependency edit did not invalidate tests");
        BuildGraphWorkspace();
        Check((int)Json(GraphReport)["evaluatedProjects"]! > 0 && original == Hash(reference), "Dependency reference changed");
        Replace("Dependency/Code.cs", "=> 2;", "=> 1;");
        Test(true, 4);
    }

    private static XElement[] Cases(bool sharded)
    {
        string[] reports = sharded ? Directory.GetDirectories(TestLogs, "shard_*_of_3") : [TestLogs];
        Check(reports.Length == (sharded ? 3 : 1), "Missing shard reports");
        return reports.SelectMany(path => XDocument.Load(path + "/test.xml").Descendants("testcase")).ToArray();
    }

    // Split launchers stage the graph's files and extras directly from runfiles.
    private static IEnumerable<(string, string)> RuntimeHashes()
    {
        foreach (var entry in Json("bazel-bin/tests.launch.json")["runtimeLayout"]!.AsArray())
        {
            var source = Path.Combine("bazel-bin/tests.runfiles", entry!["source"]!.ToString());
            var path = entry["path"]!.ToString();
            if (entry["directory"]!.GetValue<bool>())
            {
                foreach (var (file, hash) in FileHashes(source))
                    yield return (Path.Combine(path, file), hash);
            }
            else
                yield return (path, Hash(source));
        }
    }

    private void ShardTests(string protocol, bool coverage)
    {
        string[] command = coverage ? ["coverage", "//:tests", "--combined_report=lcov", "--test_output=errors"] :
            ["test", "//:tests", "--test_output=errors"];
        if (coverage) Bazel("build", "//:tests");
        var originals = coverage ? RuntimeHashes().ToDictionary() : [];
        string evidence = Path.Combine(Env("TEST_UNDECLARED_OUTPUTS_DIR"), protocol);
        string RunTests(string row, string? filter = null)
        {
            string[] extra = filter == null ? [] : [filter];
            string log = Bazel([.. command, .. extra, .. row == "cached" ? Array.Empty<string>() : ["--nocache_test_results"]]);
            if (row == "cached") Contains(log, "(cached)");
            if (!coverage) return "";
            Write(evidence + "-" + row + ".log", log);
            string report = Read("bazel-out/_coverage/_coverage_report.dat");
            Write(evidence + "-" + row + ".lcov", report);
            string section = report.Split("end_of_record").Single(s => s.Contains("SF:Dependency/Code.cs"));
            var lines = section.Split('\n').Where(l => l.StartsWith("DA:", StringComparison.Ordinal))
                .Select(l => l[3..].Split(',')).ToDictionary(p => int.Parse(p[0]), p => int.Parse(p[1]));
            Check((row == "skipped" ? lines[2] == 0 : lines[2] > 0) && lines[3] == 0, report);
            Check(!report.Contains("/private/") && !report.Contains("/_/workspace/"), "Non-portable coverage paths");
            Check(originals.Select(p => (p.Key, p.Value)).SequenceEqual(RuntimeHashes()), "Instrumentation changed runtime inputs");
            return report;
        }
        static string[] Identities(bool sharded) => Cases(sharded).Select(c => c.Attribute("classname") + ":" + c.Attribute("name")).Order().ToArray();
        var fresh = RunTests("ordinary");
        var baseline = Identities(false);
        Check(baseline.Distinct().Count() == 4 && baseline.Length == 4, "Expected four unique tests");
        if (coverage) Check(RunTests("cached") == fresh, "Cached LCOV changed");
        Replace(BuildFile, "name=\"tests\",", "name=\"tests\",shard_count=3,");
        RunTests("sharded");
        Check(Identities(true).SequenceEqual(baseline), "Shards lost or duplicated tests");
        if (!coverage) RunTests("cached");
        RunTests("filtered", Filter(protocol, "Passes"));
        Contains(Identities(true).Single(), "Passes");
        if (coverage)
        {
            RunTests("skipped", Filter(protocol, "Skipped"));
            Check(Cases(true).Single().Element("skipped") != null, "Expected skipped test");
            WorkerWrite(evidence + "-inputs.json", new
            {
                runtimeAssemblySha256 = originals[protocol == "mtp" ? "Mtp.dll" : "Xunit.Tests.dll"],
                runtimeFiles = originals, packages = Directory.GetFiles("packages", "*.nupkg").ToDictionary(p => Path.GetFileName(p), Hash)
            });
            return;
        }
        if (protocol == "vstest")
        {
            Contains(Fails([.. command, "--test_filter=DisplayName~Absent", "--nocache_test_results"]), "No tests were discovered for sharding");
            // Adapters can expose individual theory rows only at execution.
            Replace(BuildFile, "shard_count=3,", "shard_count=3,allow_empty_tests=True,");
            RunTests("row", "--test_filter=DisplayName~1");
            Contains(Identities(true).Single(), "n: 1");
        }
        Fails([.. command, "--test_env=CASE=fail", "--nocache_test_results"]);
    }
}
