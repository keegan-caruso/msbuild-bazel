internal sealed partial class Scenario
{
    const string TRoot = "dirs.proj", TNested = "src/dirs.proj", TCode = "src/Library/Code.cs",
        TLibrary = "src/Library/Library.csproj";
    string TraversalRaw => Scratch + "/raw/graph";

    void Traversal()
    {
        Copy(BuildFile + ".in", BuildFile);
        Copy(Consumer, Scratch + "/authored");
        string sdk = SdkRoot();
        Bazel("build", "@traversal_sdk//file");
        string archive = Path.Combine(BazelStdout("info", "execution_root").Trim(),
            BazelStdout("cquery", "@traversal_sdk//file", "--output=files").Trim());
        Check(Hash(archive) == "2a624920738a53b661e3d4b27a169a66da2921d174c8c742f02db8da839f0295", archive);
        var baseline = TraversalBaseline(sdk, archive, Scratch + "/authored", Scratch + "/raw");
        TraversalSync();
        Append(BuildFile, """
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_test")
            app_graph(name="graph", linux_stable_paths=True)
            msbuild_graph_binary(name="app", graph=":graph", project="src/App/App.csproj")
            msbuild_graph_test(name="tests", graph=":graph", project="tests/Tests/Tests.csproj")
            """ + "\n");
        WorkerRun(1, flags: [Sandbox]);
        TraversalPrepared();
        Check(baseline.SequenceEqual(TraversalProducts(GraphWorkspace)), "Initial Traversal products");
        TraversalTest();
        foreach (var path in new[] { TRoot, "bin", "src/bin" })
            Check(!Path.Exists(GraphWorkspace + "/" + path), "Unexpected product " + path);

        string slice = Env("TRAVERSAL_SLICE");
        bool all = slice is "" or "all";
        Check(all || slice is "selection" or "edits" or "targets", "Unknown traversal slice " + slice);
        if (all || slice == "selection") TraversalSelection(sdk, archive);
        if (all || slice == "edits") TraversalEdits(sdk);
        if (all || slice == "targets") TraversalTargets(sdk);
    }

    void TraversalSync()
    {
        WorkerSync();
        Bazel("run", "//:sync", "--", "--check");
    }

    void TraversalTest() => Bazel("test", "//:tests", Sandbox, "--nocache_test_results", "--test_output=errors");
    void TraversalPrepared() => Check((bool)Json(GraphReport)["preparedRestore"]!, "Expected prepared Restore");
    void TraversalRun(string row, int value = 1) =>
        WorkerRun(value, flags: [Sandbox, $"--build_event_json_file={Temp}/{row}.bep"]);

    static string[] TraversalProducts(string root, bool publish = false) =>
        (from file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
         where publish ? file.Contains("/publish/") : file.Contains("/bin/") && Path.GetExtension(file) is ".dll" or ".pdb"
         orderby file
         select Path.GetRelativePath(root, file) + " " + Hash(file)).ToArray();

    void TraversalMsbuild(string sdk, string work, string target, bool graph = true, bool restore = false, string extra = "")
    {
        Directory.CreateDirectory(work + "-scratch");
        Run("bash", [IntegrationDir + "/raw_namespace.sh", sdk, work, work + "-scratch", "msbuild", TRoot,
            .. restore ? new[] { "-restore" } : [], "-t:" + target, "-m:4", .. graph ? new[] { "-graphBuild" } : [],
            "-p:Configuration=Release", "-p:UseSharedCompilation=false",
            "-p:PathMap=/__rules_msbuild_graph/output/workspace=/_/workspace%2C/__rules_msbuild_graph/sdk=/_/sdk",
            .. extra == "" ? Array.Empty<string>() : [extra]]);
    }

    string[] TraversalBaseline(string sdk, string archive, string fixture, string results, string property = "")
    {
        string[] Build(string mode)
        {
            string work = results + "/" + mode;
            Copy(fixture, work);
            Copy(archive, work + "/.package-source/microsoft.build.traversal.4.1.82.nupkg");
            Write(work + "/NuGet.Config", """
                <configuration><packageSources><clear/><add key="declared" value=".package-source"/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>
                """ + "\n");
            TraversalMsbuild(sdk, work, "Build", mode == "graph", true, property);
            return TraversalProducts(work);
        }
        var ordinary = Build("ordinary");
        Check(ordinary.SequenceEqual(Build("graph")), "Ordinary/graph MSBuild products differ in " + results);
        return ordinary;
    }

    JsonArray TraversalCompilation(string sdk, string log = "bazel-bin/graph.graph/report.binlog")
    {
        string probe = Scratch + "/probe";
        string dll = probe + "/bin/Release/net10.0/Probe.dll";
        if (!File.Exists(dll))
        {
            Copy(IntegrationDir + "/CompilationLog.cs.txt", probe + "/Program.cs");
            var empty = Directory.CreateDirectory(Scratch + "/empty");
            BuildProbe(sdk, probe, ["Microsoft.Build", "Microsoft.Build.Framework"], "-p:NuGetAudit=false", "-p:RestoreSources=" + empty.FullName);
        }
        return JsonNode.Parse(Invoke(sdk + "/dotnet", [dll, log], stdoutOnly: true))!.AsArray();
    }
}
