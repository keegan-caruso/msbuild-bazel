internal sealed partial class Scenario
{
    private void WorkerSdk()
    {
        const string settings = "App/bin/Release/net10.0/appsettings.json";
        string[] products = ["App/bin/Release/net10.0/App.dll", "App/bin/Release/net10.0/App.pdb",
            "Library/bin/Release/net10.0/Library.dll", "Library/bin/Release/net10.0/Library.pdb", settings];
        Copy("BUILD.bazel.in", BuildFile);
        var (sdk, baseline) = SdkBaseline(products, worker: true);
        DeclareSdkApp("bounded_worker");
        string[] options = [Sandbox];
        void Build(string row, int value, int config = 42) =>
            SdkBuild(row, options, $"WORKER:{value}:{config}", row switch
            {
                "noop" => ["MSBuildGraph", "MSBuildGraphRestore"],
                "body" or "api" or "config" => ["MSBuildGraphRestore"],
                _ => []
            });
        Build("seed", 1);
        Check(baseline == SdkDigests(GraphWorkspace, "seed", products), "Worker product parity");
        Build("noop", 1);
        Replace(BuildFile, Stable, Stable + ", profile_build=True");
        Build("replay", 1);
        SdkLibraryEdit(api: false);
        Build("body", 2);
        SdkLibraryEdit(api: true);
        Build("api", 2);
        Replace("App/appsettings.json", "42", "43");
        Build("config", 2, 43);
        Replace(AppProject, """<Project Sdk="Microsoft.NET.Sdk.Worker">""", """<Project><Sdk Name="Microsoft.NET.Sdk.Worker" />""");
        Bazel("run", "//:sync");
        Build("sdk-element", 2, 43);
        Replace(BuildFile, Stable, Stable + ", target=\"Publish\"");
        Build("publish", 2, 43);
        Check(File.Exists(GraphWorkspace + "/App/bin/Release/net10.0/publish/appsettings.json"), "Missing published settings");
        options = SdkClean("bounded_worker");
        Build("uncached", 2, 43);
        Write(LibraryCode, "invalid C#\n");
        Contains(Fails(["run", "//:app", ..options]), "error CS");
        Write(LibraryCode, "public class Library { public static int Value() => 3; }\n");
        Build("recovery", 3, 43);

        // Exercise the official SDK template without changing its project or sources.
        const string template = "UpstreamWorker", project = "UpstreamWorker/UpstreamWorker.csproj";
        Write(Temp + "/template.log", Run(sdk + "/dotnet", "new", "worker", "--name", template, "--output", template,
            "--framework", "net10.0", "--no-restore"));
        var source = Scratch + "/template-source";
        foreach (var path in new[] { template, "Directory.Build.props" }) Copy(path, source + "/" + path);
        Copy(Authored + "/.package-source", source + "/.package-source");
        string[] outputs = ["UpstreamWorker/bin/Release/net10.0/UpstreamWorker.dll", "UpstreamWorker/bin/Release/net10.0/UpstreamWorker.pdb"];
        string Raw(string row, bool graph) =>
            SdkDigests(SdkRawBuild(sdk, source, row, project, graph, parallel: false), row, outputs);
        var ordinary = Raw("template-ordinary", false);
        Check(ordinary == Raw("template-graph", true), "Template graph parity");
        SdkEntry(AppProject, project);
        var mappings = Json("mappings.json");
        var projects = mappings["projects"]!.AsObject();
        projects[project] = projects[AppProject]!.DeepClone();
        projects.Remove(AppProject);
        Save("mappings.json", mappings);
        Bazel("run", "//:sync");
        Bazel(["build", "//:graph", ..options]);
        Check(ordinary == SdkDigests(GraphWorkspace, "template-build", outputs), "Template product parity");
        Check(Hash(project) == Hash(source + "/" + project), "Template modified");
        Append(BuildFile, $"msbuild_graph_binary(name=\"upstream_app\", graph=\":graph\", project=\"{project}\")\n");
        Bazel(["build", "//:upstream_app", ..options]);
        var output = Invoke("env", ["-u", "RUNFILES_DIR", "-u", "RUNFILES_MANIFEST_FILE", "-u", "TEST_SRCDIR",
            "timeout", "--preserve-status", "--signal=INT", "3s", "bazel-bin/upstream_app"], alternateExit: 130);
        Write(Temp + "/template-run.log", output);
        Contains(output, "Worker running at:");
        Contains(output, "Application is shutting down...");
    }
}
