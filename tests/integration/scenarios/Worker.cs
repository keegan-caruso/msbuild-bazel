internal sealed partial class Scenario
{
    private const string W0 = "P0/P0.csproj", W1 = "P1/P1.csproj", W2 = "P2/P2.csproj", WCode = "P0/Code.cs";
    static readonly string[] WorkerFlags = ["--strategy=MSBuildGraph=linux-sandbox", "--disk_cache=", "--remote_cache="];

    JsonNode WorkerConfig(string project = W2) => Json(Contract)["Projects"]![project]!["Configurations"]![0]!;
    (string, string) WorkerOutputs() => (Hash(Contract), Hash(GraphDefs));
    void WorkerSync() => Bazel("run", "//:sync");
    void WorkerClean() { Shutdown(); Bazel("clean"); }
    void WorkerWrite(string path, object value) => Write(path, JsonSerializer.Serialize(value));
    object WorkerDocs(string path, params string[] targets) =>
        new Dictionary<string, object> { [path] = new { sha256 = Hash(path), targets } };
    void WorkerNode(string project, string xml) => Replace(project, "</Project>", xml + "</Project>");
    void WorkerProperty(string project, string xml) => Replace(project, "</PropertyGroup>", xml + "</PropertyGroup>");
    void WorkerApp(string options = ", linux_stable_paths=True, profile_build=True") =>
        Append(BuildFile, $$"""
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary")
            app_graph(name="graph"{{options}})
            msbuild_graph_binary(name="app", graph=":graph", project="P2/P2.csproj")
            """ + "\n");

    void WorkerRun(int expected, int? evaluated = null, string name = "app", string[]? flags = null)
    {
        var result = BazelStdout(["run", "//:" + name, .. flags ?? WorkerFlags]);
        Check(result.TrimEnd().Split('\n').Last() == expected.ToString(), result);
        if (evaluated != null)
            Check((int)Json("bazel-bin/graph.graph/report.json")["evaluatedProjects"]! == evaluated, name + " evaluation count");
    }

    string[] WorkerProducts(string root, bool binOnly = false) =>
        (from project in Directory.GetDirectories(root, "P*")
         from folder in Directory.GetDirectories(project)
         where Path.GetFileName(folder) == "bin" || (!binOnly && Path.GetFileName(folder) == "obj")
         from file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
         where Path.GetExtension(file) is ".dll" or ".pdb"
         orderby file
         select Path.GetRelativePath(root, file) + " " + Hash(file)).ToArray();

    void WorkerFresh(int expected, int? evaluated = null)
    {
        var before = WorkerProducts(GraphWorkspace);
        WorkerClean();
        WorkerRun(expected, evaluated);
        Check(before.Length > 0 && before.SequenceEqual(WorkerProducts(GraphWorkspace)), "Clean DLL/PDB parity");
    }

    void WorkerProbe(bool reuse)
    {
        Copy(IntegrationDir + "/fixtures/worker", Consumer);
        var sdk = Path.GetDirectoryName(Run("realpath", Path.GetFullPath(Env("WORKER_DOTNET"), runfiles)).Trim())!;
        var probe = Scratch + "/probe";
        var name = reuse ? "EvaluationReuse" : "EvaluationTransfer";
        Directory.CreateDirectory(probe);
        Copy($"{IntegrationDir}/{name}.cs.txt", probe + "/Program.cs");
        Copy(Rules + "/tools/MSBuildEvaluationCounter.cs", probe + "/MSBuildEvaluationCounter.cs");
        Copy(Rules + "/tools/GraphBuild/GraphProfile.cs", probe + "/GraphProfile.cs");
        var libraries = new List<string> { "Microsoft.Build", "Microsoft.Build.Framework" };
        if (reuse)
        {
            foreach (var path in new[] { "FileDigests.cs", "GraphBuild/ContractFiles.cs", "RelativePathComponents.cs" })
                Copy(Rules + "/tools/" + path, probe + "/" + Path.GetFileName(path));
            libraries.Add("Microsoft.Build.Utilities.Core");
        }
        BuildProbe(sdk, probe, libraries);
        void Execute(string dir, string argument)
        {
            Run(sdk + "/dotnet", "restore", dir + "/" + W2, "--source", dir, "-p:NuGetAudit=false");
            Run(sdk + "/dotnet", probe + "/bin/Release/net10.0/Probe.dll", dir, sdk, argument);
        }
        if (reuse)
        {
            var dir = Directory.CreateDirectory(Scratch + "/evaluated").FullName;
            foreach (var file in new[] { DirectoryProps, "P0", "P1", "P2" }) Copy(file, dir + "/" + file);
            Execute(dir, Temp + "/evaluation.json");
            if (Env("TEST_UNDECLARED_OUTPUTS_DIR") is { Length: > 0 } output)
                Copy(Temp + "/evaluation.json", output + "/evaluation.json");
            return;
        }
        string[] Products(string mode)
        {
            var dir = Scratch + "/" + mode;
            foreach (var item in Directory.GetFileSystemEntries(Consumer).Where(p => !Path.GetFileName(p).StartsWith("bazel-")))
                Copy(item, dir + "/" + Path.GetFileName(item));
            Execute(dir, mode);
            return WorkerProducts(dir, true);
        }
        var partial = Products("partial");
        var full = Products("full");
        Check(partial.Length > 0 && partial.SequenceEqual(full), "Full-state transfer changed products");
    }

    static void BuildProbe(string sdk, string probe, List<string> libraries, params string[] options)
    {
        var references = string.Concat(libraries.Select(lib => $"<Reference Include=\"{lib}\" HintPath=\"$(MSBuildBinPath)/{lib}.dll\" />"));
        Write(probe + "/Probe.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
              <ItemGroup>{references}</ItemGroup>
            </Project>
            """);
        Run(sdk + "/dotnet", ["build", probe + "/Probe.csproj", "-c", "Release", "-p:UseSharedCompilation=false", .. options]);
    }
}
