using System.Xml.Linq;

internal sealed partial class Scenario
{
    // Build on Linux, then exercise the target launchers on the Mac. A Linux
    // executor cannot run the target SDK under Bazel's TestRunner.
    public void CrossOsExecution()
    {
        string endpoint = Env("RULES_MSBUILD_REMOTE_EXECUTOR");
        Check(endpoint.Length > 0, "Set RULES_MSBUILD_REMOTE_EXECUTOR to a managed graph worker");
        string testEndpoint = Env("RULES_MSBUILD_REMOTE_TEST_EXECUTOR");
        string workerLock = Read(Path.Combine(Rules, "msbuild/source_native/debian-trixie.sha256")).Trim();
        string evidence = Env("TEST_UNDECLARED_OUTPUTS_DIR");
        string Log(string name) => Path.Combine(Temp, name + ".execution.json");
        string Remote(string name, string verb, string[] args, params string[] required)
        {
            string log = Log(name);
            string tier = verb == "test" ? "managed_test" : "managed_graph";
            string platform = "@rules_msbuild//msbuild/source_native:" + tier + "_platform";
            string[] target = verb == "test" ? ["--platforms=" + platform, "--nocache_test_results", "--test_output=errors"] : [];
            string result = Bazel([verb, "--remote_executor=" + (verb == "test" ? testEndpoint : endpoint),
                "--spawn_strategy=remote", "--noremote_local_fallback", "--extra_execution_platforms=" + platform, .. target,
                "--noremote_accept_cached", "--remote_download_outputs=all", "--jobs=2", "--execution_log_json_file=" + log, .. args]);
            var actions = Actions(log);
            foreach (var action in actions)
            {
                var properties = action["platform"]!["properties"]!.AsArray().ToDictionary(
                    p => p!["name"]!.ToString(), p => p!["value"]!.ToString());
                Check((string?)action["runner"] == "remote" && (bool?)action["cacheHit"] == false &&
                    (int?)action["exitCode"] == 0 && properties.GetValueOrDefault("rules-msbuild-worker") == tier + "_worker" &&
                    properties.GetValueOrDefault("rules-msbuild-lock") == workerLock,
                    $"{name}: unexpected execution of {action["mnemonic"]} by {action["runner"]}");
            }
            var counts = actions.CountBy(a => a["mnemonic"]!.ToString()).ToDictionary();
            WorkerWrite(Path.Combine(evidence, name + ".json"), counts);
            Console.WriteLine($"{name} remote actions: {JsonSerializer.Serialize(counts)}");
            foreach (string mnemonic in required) Check(counts.ContainsKey(mnemonic), $"{name}: missing {mnemonic}");
            return result;
        }

        const string graph = "MSBuildGraph", restore = "MSBuildGraphRestore";
        Contains(Remote("app", "run", ["//:app"], "MSBuildSyncPrepare", graph), Greeting);
        Append("Library/Message.cs", "\npublic class PublicEdit {}\n");
        Contains(Remote("edit", "run", ["//:app"], graph), Greeting);
        Append(BuildFile, """

            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_explain")
            msbuild_explain(name="explain", target="//:graph")
            """);
        Contains(Remote("explain", "run", ["//:explain", "--", Log("app"), Log("edit")]), "changed Library/Message.cs");

        void Partitions(string name, int expected)
        {
            Append(BuildFile, PartitionTargets + $$"""
                app_graph(name="grouped", cache_restore=True, partitions={
                    "app":["App/App.csproj"], "middle":["Left/Left.csproj","Right/Right.csproj"], "shared":["Leaf/Leaf.csproj"],
                })
                """);
            Remote(name, "build", ["//:delivery", "//:control"], restore, graph);
            VerifyDelivery(expected);
        }

        Diamond();
        Write(BuildFile, DiamondBuild());
        Remote("groups", "build", ["//:delivery", "//:control"], "MSBuildSyncPrepare", graph);
        VerifyDelivery(2);

        Write(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_sync")
            msbuild_sync(name="sync", projects=["App/App.csproj"])

            """);
        Remote("sync", "run", ["//:sync"]);
        Remote("check", "run", ["//:sync", "--", "--check"]);
        Partitions("shared", 2);

        // Partitioned package builds require plain managed libraries. Keep
        // the test SDKs and their build targets in whole graphs below.
        PackNumber();
        Write("mapping.json", """{"projectDefaults":{"referenceBoundary":true}}""");
        WriteProject(LeafProject, items: """<ItemGroup><PackageReference Include="Number" Version="1.0.0" /></ItemGroup>""");
        Write(LeafCode, "public static class Leaf { public static int Value() => Number.Value; }");
        Write(BuildFile, $$"""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_sync", "msbuild_nuget_package", "msbuild_package_lock")
            {{NugetArchive("number", "Number", "1.0.0", "Number.1.0.0.nupkg")}}
            msbuild_package_lock(name="lock", packages=[":number"])
            msbuild_sync(name="sync", projects=["App/App.csproj"], mappings="mapping.json", package_lock=":lock")

            """);
        Remote("package-sync", "run", ["//:sync"], "MSBuildNugetExtract");
        Partitions("cached", 80);

        foreach (string protocol in new[] { "mtp", "vstest" })
        {
            RestoreFixture();
            bool mtp = protocol == "mtp";
            ProtocolFixture(mtp, coverage: false);
            Remote(protocol + "-sync", "run", ["//:sync"], "MSBuildNugetExtract");
            Append(BuildFile, """
                load(":graph.generated.bzl", "app_graph")
                app_graph(name="graph", cache_restore=True)

                """ + ProtocolTargets(mtp, coverage: false));
            Remote(protocol, "build", ["//:tests"], restore, graph);
            if (!mtp)
            {
                var runner = Json("bazel-bin/tests.launch.json")["testOptions"]!["runner"]!.ToString();
                Contains(runner, "/packages/microsoft.testplatform.cli.package/contentFiles/any/net10.0/vstest.console.dll");
            }
            var start = Launch(Path.GetFullPath("bazel-bin/tests"));
            string xml = Path.Combine(evidence, protocol + ".xml");
            start.Environment["TEST_UNDECLARED_OUTPUTS_DIR"] = Path.Combine(evidence, protocol);
            start.Environment["XML_OUTPUT_FILE"] = xml;
            Complete(start);
            VerifyProtocol(xml);
            if (testEndpoint.Length == 0) continue;
            // Bazel's test setup script needs the managed test worker's shell utilities.
            Remote(protocol + "-linux", "test", ["//:tests"], "TestRunner");
            string linuxXml = Path.Combine(evidence, protocol + "-linux.xml");
            Copy(TestLogs + "/test.xml", linuxXml);
            VerifyProtocol(linuxXml);
        }

        static void VerifyProtocol(string path)
        {
            var report = XDocument.Load(path);
            Check(report.Descendants("testcase").Count() == 4 && report.Descendants("skipped").Count() == 1 &&
                !report.Descendants("failure").Any(), report.ToString());
        }
    }
}
