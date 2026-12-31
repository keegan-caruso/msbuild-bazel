using System.Text.Json.Nodes;
using RulesMSBuild;

public sealed class GraphRunfiles : GraphFixture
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
            var graph = ReadJson("workspace/graph.generated.json");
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
        BuildDotnetProject(PathOf("host/Host.csproj"), ["-warnaserror", "--disable-build-servers", "-p:NuGetAudit=false"]);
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
                Json("request.json", request);
                var env = new Dictionary<string, string?> { ["RULES_MSBUILD_RUNFILES"] = index == 0 ? common : PathOf("MANIFEST"), ["ARGUMENT_RECEIPT"] = receipt, ["TEST_UNDECLARED_OUTPUTS_DIR"] = PathOf($"{index}-{protocol}-results") };
                foreach (string key in new[] { "XML_OUTPUT_FILE", "TESTBRIDGE_TEST_ONLY", "TEST_TOTAL_SHARDS", "TEST_SHARD_INDEX", "TEST_SHARD_STATUS_FILE" }) env[key] = null;
                DotnetRun([ArtifactRunner, "test-protocol", PathOf("request.json")], env: env).Check();
                Assert.True(File.Exists(receipt));
            }
    }

    [Fact]
    public void RelativeManifestTargetsStayInTheRunfilesTree()
    {
        Write("MANIFEST", $"""
            repo/bin/link ../data
            repo/data {PathOf("physical file")}
            repo/bin/dir ./alias
            repo/bin/alias ../../other/tree
            repo/root ..
            other/tree {PathOf("physical tree")}
            repo/one two
            repo/two one
            repo/escape ../../outside
            outside {PathOf("outside")}
            repo/missing ./absent
            """);
        var files = new Runfiles(PathOf("MANIFEST"));
        Assert.Equal(PathOf("physical file"), files.Resolve("repo/bin/link"));
        Assert.Equal(PathOf("physical tree", "child"), files.Resolve("repo/bin/dir/child"));
        Assert.Equal(PathOf("physical tree", "child"), files.Resolve("repo/root/other/tree/child"));
        Assert.Throws<InvalidDataException>(() => files.Resolve("repo/one"));
        Assert.Throws<InvalidDataException>(() => files.Resolve("repo/escape"));
        Assert.Throws<FileNotFoundException>(() => files.Resolve("repo/missing"));
    }

    [Fact]
    public void ParserRejectsUnsafePathsAndResolvesManifests()
    {
        static void Check(bool condition) { if (!condition) throw new Exception("Runfiles assertion failed"); }
        static void Reject(Action operation) { try { operation(); } catch (InvalidDataException) { return; } catch (FileNotFoundException) { return; } throw new Exception("Expected rejection"); }
        static string Escape(string value) => value.Replace("\\", "\\b").Replace(" ", "\\s").Replace("\n", "\\n");
        var root = Root;
        Directory.CreateDirectory(root);
        var tree = Path.Combine(root, "physical tree");
        Directory.CreateDirectory(tree);
        File.WriteAllText(Path.Combine(tree, "child.txt"), "tree");
        var alternate = Path.Combine(root, "alternate.txt");
        File.WriteAllText(alternate, "override");
        var manifest = Path.Combine(root, "MANIFEST");
        File.WriteAllText(manifest, $"repo/tree {tree}\nrepo/tree/child.txt {alternate}\nrepo/tree/child.txt {alternate}\n repo/space\\skey {Escape(alternate)}\n");
        var runfiles = new Runfiles(manifest);
        Check(runfiles.Resolve("repo/tree") == tree);
        Check(runfiles.Resolve("repo/tree/child.txt") == alternate);
        Check(runfiles.Resolve("repo/space key") == alternate);
        Check(new Runfiles(root).Resolve("not-created/file.txt") == Path.GetFullPath("not-created/file.txt", root));
        Reject(() => runfiles.Resolve("repo/absent"));
        foreach (var path in new[] { "", "../outside", "repo/../outside", "/absolute", "repo\\child", "repo//child", "repo/./child", "repo/zero\0" })
        {
            Reject(() => runfiles.Resolve(path));
            Reject(() => new Runfiles(root).Resolve(path));
        }
        foreach (var value in new[] { $"repo/key {alternate}\nrepo/key {tree}\n", "../outside /tmp/file\n", " repo/key\\x /tmp/file\n", " repo/key /tmp/end\\\n", "repo/key\n", "\n" })
        {
            File.WriteAllText(manifest, value);
            Reject(() => new Runfiles(manifest));
        }
        // Escaped physical paths may contain backslashes and newlines; no files need
        // exist at parser time. On Windows a backslash remains a native separator.
        var physical = Path.Combine(root, "back\\slash\nline");
        File.WriteAllText(manifest, $" repo/escaped {Escape(physical)}\n");
        Check(new Runfiles(manifest).Resolve("repo/escaped") == Path.GetFullPath(physical));
        File.WriteAllText(manifest, $"repo/tree {tree}\n");
        Check(new Runfiles(manifest).Resolve("repo/tree/child.txt") == Path.Combine(tree, "child.txt"));
        var mapping = Path.Combine(root, "_repo_mapping");
        File.WriteAllText(mapping, "external+,alias,other+\n,alias,repo+\n");
        File.WriteAllText(manifest, $"_repo_mapping {mapping}\n_main/.runfile \nrepo+/tree {tree}\nrepo+/tree/empty \n");
        runfiles = new Runfiles(manifest);
        Check(runfiles.Resolve("alias/tree/child.txt") == Path.Combine(tree, "child.txt"));
        Check(runfiles.Resolve("repo+/tree/child.txt") == Path.Combine(tree, "child.txt"));
        Check(new Runfiles(root).Resolve("alias/tree/child.txt") == Path.Combine(root, "repo+", "tree", "child.txt"));
        Reject(() => runfiles.Resolve("_main/.runfile"));
        Reject(() => runfiles.Resolve("alias/tree/empty"));
        Reject(() => runfiles.Resolve("Alias/tree/child.txt"));
        File.WriteAllText(mapping, ",alias,..\n");
        Reject(() => new Runfiles(manifest));
        Reject(() => new Runfiles(Path.Combine(root, "missing-manifest")));
        Console.WriteLine("PASS: directory and manifest lookup, prefix and exact overrides, escapes, duplicates, missing and unsafe controls");
    }
}
