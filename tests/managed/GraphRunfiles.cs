using System.Text.Json;
using System.Text.Json.Nodes;

public sealed partial class GraphRunfiles : GraphFixture
{
    public GraphRunfiles() : base(0) { }

    [Fact]
    public void SyncResolvesDeclaredProducerAndToolClosure()
    {
        Write("workspace/App.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        Write("runfiles tree/repo/produced.cs", "public class Produced {}");
        Write("runfiles tree/repo/closures/Task.dll", "inert evaluation binding");
        Write("inputs.json", """{"inputs":[{"path":"generated/Produced.cs","label":"//:producer","runfile":"repo/produced.cs"}],"packages":[],"packageLock":null,"bindings":[{"label":"//:tool","property":"DeclaredTool","runfiles":["repo/closures"],"entry":"Task.dll","closure":true}]}""");
        Write("MANIFEST", $"repo/produced.cs {PathOf("runfiles tree/repo/produced.cs")}\nrepo/closures {PathOf("runfiles tree/repo/closures")}\n");
        foreach (string location in new[] { "runfiles tree", "MANIFEST" })
        {
            Command(Runner, PathOf("workspace"), SelectedSdk, "App.csproj", "--inputs", PathOf("inputs.json"), "--runfiles", PathOf(location));
            var graph = JsonNode.Parse(Read("workspace/graph.generated.json"))!;
            Assert.Contains(graph["Projects"]!["App.csproj"]!["Configurations"]![0]!["Inputs"]!.AsArray(), p => p!.GetValue<string>() == "generated/Produced.cs");
            Assert.Equal(".graph-tools/0/Task.dll", graph["ToolProperties"]!["DeclaredTool"]!.GetValue<string>());
        }
    }

    [Fact]
    public void TestProtocolResolvesRuntimeSettingsDataAndAdapters()
    {
        Write("host/Host.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>""");
        Write("host/Program.cs", """
            using System.Text.Json;
            if (File.ReadAllText("input.txt") != "declared data") return 7;
            var output = args.Contains("--results-directory") ? args[Array.IndexOf(args, "--results-directory") + 1] : args.Single(a => a.StartsWith("/ResultsDirectory:"))[18..];
            var settings = args.Contains("--config-file") ? args[Array.IndexOf(args, "--config-file") + 1] : args.Single(a => a.StartsWith("/Settings:"))[10..];
            if (File.ReadAllText(settings) != "declared settings") return 8;
            if (args.Any(a => a.StartsWith("/TestAdapterPath:")) && File.ReadAllText("adapter.txt") != "declared adapter") return 9;
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "results.trx"), "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><Results><UnitTestResult testName='Runfiles' outcome='Passed'/></Results><ResultSummary outcome='Completed'><Counters total='1'/></ResultSummary></TestRun>");
            File.WriteAllText(Environment.GetEnvironmentVariable("ARGUMENT_RECEIPT")!, JsonSerializer.Serialize(args));
            return 0;
            """);
        Command("build", PathOf("host/Host.csproj"), "-c", "Release", "-warnaserror", "--disable-build-servers", "-p:NuGetAudit=false");
        string payload = PathOf("host/bin/Release/net11.0");
        Write("runfiles tree/repo/adapter/adapter.txt", "declared adapter");
        Write("runfiles tree/repo/settings.txt", "declared settings");
        Write("runfiles tree/repo/input.txt", "declared data");
        Write("MANIFEST", $"repo {PathOf("runfiles tree/repo")}\nrepo/runtime {payload}\nrepo/host {SDK}\nrepo/runner.dll {Path.Combine(payload, "Host.dll")}\n");
        string common = Path.GetPathRoot(Root)!;
        for (int index = 0; index < 2; index++)
            foreach (string protocol in new[] { "mtp", "vstest" })
            {
                string Logical(string physical, string logical) => index == 0 ? Path.GetRelativePath(common, physical).Replace('\\', '/') : logical;
                string receipt = PathOf($"{index}-{protocol}-arguments.json");
                var request = new
                {
                    entry = Logical(payload, "repo/runtime"),
                    assembly = "Host",
                    data = new[] { new { source = Logical(PathOf("runfiles tree/repo/input.txt"), "repo/input.txt"), path = "input.txt" } },
                    runtimeHost = new { directory = Logical(SDK, "repo/host"), entryPoint = Path.GetFileName(Dotnet), launchMode = "dotnet" },
                    testOptions = new { protocol, settings = Logical(PathOf("runfiles tree/repo/settings.txt"), "repo/settings.txt"), runner = Logical(Path.Combine(payload, "Host.dll"), "repo/runner.dll"), adapters = new[] { Logical(PathOf("runfiles tree/repo/adapter"), "repo/adapter") } }
                };
                Write("request.json", JsonSerializer.Serialize(request));
                var env = new Dictionary<string, string?> { ["RULES_MSBUILD_RUNFILES"] = index == 0 ? common : PathOf("MANIFEST"), ["ARGUMENT_RECEIPT"] = receipt, ["TEST_UNDECLARED_OUTPUTS_DIR"] = PathOf($"{index}-{protocol}-results") };
                foreach (string key in new[] { "XML_OUTPUT_FILE", "TESTBRIDGE_TEST_ONLY", "TEST_TOTAL_SHARDS", "TEST_SHARD_INDEX", "TEST_SHARD_STATUS_FILE" }) env[key] = null;
                var result = Run(Dotnet, [ArtifactRunner, "test-protocol", PathOf("request.json")], env: env);
                Assert.True(result.Code == 0, result.Stdout + result.Stderr);
                Assert.True(File.Exists(receipt));
            }
    }
}
