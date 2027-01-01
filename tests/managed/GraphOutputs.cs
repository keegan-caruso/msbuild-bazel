using System.Text.Json;
using System.Text.Json.Nodes;

public sealed class GraphOutputs : ArtifactFixture
{
    private const string GraphOutput = "graph-output";

    [Fact]
    public void ProjectSelectionUsesConfiguredOutputsAndRequiresOneFramework()
    {
        Write("workspace/bin/Custom App.dll", "build");
        Write("workspace/publish/Custom App.dll", "publish");
        Write("workspace/lib/Lib.dll", "library");
        Write("contract.json", """
            {
              "Projects":{
                "App.csproj":{"Configurations":[{"OutputDirectories":["bin"],"PublishDirectory":"publish"}]},
                "Lib.csproj":{"OutputDirectories":["lib"]}
              },
              "ProjectOutputs":{
                "App.csproj|net10.0":["other","Old.dll","Exe"],
                "App.csproj|net11.0":["bin","Custom App.dll","WinExe"],
                "Lib.csproj|net11.0":["lib","Lib.dll","Library"]
              },
              "PublishOutputs":{"App.csproj|net11.0":["publish","Custom App.dll","Exe"]}
            }
            """);
        var select = new { project = "App.csproj", framework = "", entry = PathOf("entry") };
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace"), path = "", output = PathOf("out"), selection = select, target = "Build" };
        Assert.Contains("Select one Build project/framework", Reject(GraphOutput, request));
        Assert.Contains("Select one Build project/framework", Reject(GraphOutput, request with { selection = select with { framework = "net9.0" } }));
        Invoke(GraphOutput, request with { selection = select with { framework = "net11.0" } });
        ExpectBytes("build", "out/Custom App.dll");
        ExpectBytes("Custom App.dll", "entry");
        Invoke(GraphOutput, request with { output = PathOf("published"), target = "Publish" });
        ExpectBytes("publish", "published/Custom App.dll");
        var library = select with { project = "Lib.csproj" };
        Assert.Contains("require an executable project", Reject(GraphOutput, request with { selection = library }));
        var launch = new { testOptions = new { protocol = "vstest" }, entry = "_main/tests.runtime" };
        Invoke(GraphOutput, new { request.contract, request.workspace, request.path, output = PathOf("tests"),
            selection = new { library.project, library.entry, launch } });
        ExpectBytes("library", "tests/Lib.dll");
        var resolved = JsonNode.Parse(Read("entry"))!;
        Assert.Equal("Lib", (string?)resolved["assembly"]);
        Assert.Equal(launch.entry, (string?)resolved["entry"]);
    }

    [Fact]
    public void GraphOutputRequiresDeclaredOwnership()
    {
        Write("workspace/source.txt", "source");
        Write("workspace/out/product.nupkg", "product");
        Write("contract.json", """{"Projects":{"App.csproj":{"Configurations":[{"OutputDirectories":["out"]}]}}}""");
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace"), path = "out/product.nupkg", output = PathOf("export/product.nupkg") };
        Invoke(GraphOutput, request);
        ExpectBytes("product", "export/product.nupkg");
        Assert.Contains("not declared", Reject(GraphOutput, request with { path = "source.txt" }));
        Assert.Contains("Missing graph output", Reject(GraphOutput, request with { path = "out/missing" }));
    }

    [Fact]
    public void GraphTreeRespectsTargetAndDirectoryBoundaries()
    {
        Write("workspace/out/publish/nested/App.dll", "app");
        Write("workspace/out/build.txt", "build");
        Write("contract.json", """
            {"Projects":{"App":{
                "OutputFiles":["out/build.txt"],
                "Configurations":[{"PublishDirectory":"out/publish","PackOutputFiles":["out/App.nupkg"]}]
            }}}
            """);
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace"), path = "out", output = PathOf("export"), directory = true, target = "Publish" };
        Invoke(GraphOutput, request);
        ExpectBytes("app", "export/publish/nested/App.dll");
        ExpectBytes("build", "export/build.txt");
        Assert.Contains("not declared: out/publish", Reject(GraphOutput, request with { target = "Pack" }));
        Directory.CreateDirectory(PathOf("workspace/out/publish-extra"));
        Assert.Contains("not declared: out/publish-extra", Reject(GraphOutput, request));
    }

    [Fact]
    public void GraphTreeOwnershipAndLinkRejection()
    {
        Directory.CreateDirectory(PathOf("workspace/out/empty"));
        Write("workspace/out/nested/reference.dll", "reference");
        Write("contract.json", """{"Projects":{"Bootstrap":{"OutputDirectories":["out"]}}}""");
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace") + "/", path = "out", output = PathOf("export"), directory = true };
        Invoke(GraphOutput, request);
        ExpectBytes("reference", "export/nested/reference.dll");
        Assert.True(Directory.Exists(PathOf("export/empty")));
        Assert.Contains("not declared", Reject(GraphOutput, request with { path = "other" }));
        Assert.Contains("Missing graph output", Reject(GraphOutput, request with { path = "out/missing" }));
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(PathOf("workspace/out/link"), PathOf("workspace/out/nested"));
            Assert.Contains("contains a link", Reject(GraphOutput, request));
            Assert.Contains("contains a link", Reject(GraphOutput, request with { path = "out/link/reference.dll", directory = false }));
        }
    }

    [Fact]
    public void GraphTreeAcceptsOnlyOneBazelFileLink()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Bazel Linux sandbox file links");
        Directory.CreateDirectory(PathOf("workspace/out"));
        Write("artifact", "reference");
        File.CreateSymbolicLink(PathOf("workspace/out/A.dll"), PathOf("artifact"));
        Write("contract.json", """{"Projects":{"A":{"OutputDirectories":["out"]}}}""");
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace"), path = "out", output = PathOf("export"), directory = true, bazelInputs = true };
        Invoke(GraphOutput, request);
        ExpectBytes("reference", "export/A.dll");
        File.Delete(PathOf("artifact"));
        File.CreateSymbolicLink(PathOf("artifact"), request.contract);
        Assert.Contains("contains a link", Reject(GraphOutput, request));
    }

    [Fact]
    public void RestoreTreeExportUsesRestoreOwnership()
    {
        Write("prepared/obj/project.assets.json", "{}");
        Write("prepared/build.dll", "build");
        Write("contract.json", """{"Projects":{"A":{"OutputFiles":["build.dll"]}},"Restore":{"Outputs":["obj/project.assets.json"]}}""");
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("prepared"), path = "obj", output = PathOf("export"), directory = true, restore = true };
        Invoke(GraphOutput, request);
        ExpectBytes("{}", "export/project.assets.json");
        Assert.Contains("not declared", Reject(GraphOutput, request with { path = "build.dll", directory = false }));
        Assert.Contains("not declared", Reject(GraphOutput, request with { restore = false }));
    }

    [Fact]
    public void GraphTreeCanCombineExplicitFileOwners()
    {
        Write("workspace/refs/A.dll", "A");
        Write("workspace/refs/B.dll", "B");
        Write("contract.json", """{"Projects":{"A":{"OutputFiles":["refs/A.dll"]},"B":{"OutputFiles":["refs/B.dll"]}}}""");
        var request = new { contract = PathOf("contract.json"), workspace = PathOf("workspace"), path = "refs", output = PathOf("export"), directory = true };
        Invoke(GraphOutput, request);
        Assert.Equal(["A.dll", "B.dll"], Directory.EnumerateFileSystemEntries(request.output).Select(Path.GetFileName).Order());
        Write("workspace/refs/unowned.txt", "not a product");
        Assert.Contains("not declared", Reject(GraphOutput, request));
    }

    [Fact]
    public void ContractSelectionProjectsPartitionWithoutGraphBuild()
    {
        const string app = "App.csproj", lib = "Lib.csproj", unused = "Unused.csproj";
        string[] projects = [app, lib, unused];
        Json("contract.json", new
        {
            Version = 3, Entry = app, SdkVersion, Properties = new { }, SharedInputs = new[] { "global.json" },
            RestorePlan = "ProjectOnly", RestoreLockedMode = Array.Empty<string>(), ExecutionEngine = "InProcess",
            DefinitionDigests = new Dictionary<string, string> { [app] = "aaa", [lib] = "bbb", [unused] = "ccc" },
            PartitionReferences = new Dictionary<string, string[]> { [app] = [lib], [lib] = [], [unused] = [] },
            Projects = projects.ToDictionary(project => project, project => new
            {
                Inputs = new[] { project }, OutputDirectories = Array.Empty<string>(),
                Configurations = new[] { new
                {
                    Properties = new { }, Inputs = new[] { project, Path.ChangeExtension(project, "cs") },
                    OutputDirectories = new[] { Path.GetFileNameWithoutExtension(project).ToLowerInvariant() },
                    ReferenceBoundary = true
                } }
            })
        });

        void Select(Dictionary<string, object> plans)
        {
            Json("selection.json", plans);
            Command(ArtifactRunner, "select", PathOf("contract.json"), PathOf("selection.json"));
        }
        static object Plan(string entry, string[] projects, Dictionary<string, object> external) =>
            new { Entries = new[] { entry }, Projects = projects, ExternalProjects = external };
        static string[] Keys(JsonNode contract, string key) => contract[key]!.AsObject().Select(pair => pair.Key).ToArray();
        static string[] Inputs(JsonNode contract, string project) =>
            contract["Projects"]![project]!["Configurations"]![0]!["Inputs"]!.Deserialize<string[]>()!;

        var output = PathOf("app.contract.json");
        var external = new { Framework = "net11.0", Implementation = "lib/Lib.dll", Reference = "obj/ref/Lib.dll",
            Symbols = "lib/Lib.pdb", ResolveDependencies = false, ReferenceOnly = false };
        Select(new() { [output] = Plan(app, [lib, app], new() { [lib] = external }) });
        var selected = ReadJson(output);
        Assert.Equal("App.csproj", selected["Entry"]!.GetValue<string>());
        Assert.Equal(["Lib.csproj", "App.csproj"], Keys(selected, "Projects"));
        Assert.Equal(["App.csproj", "Lib.csproj"], Keys(selected, "Projects").Order());
        Assert.Equal(["App.csproj", "Lib.csproj"], Keys(selected, "DefinitionDigests").Order());
        var libInputs = Inputs(selected, lib);
        Assert.Equal(["Lib.csproj", ".graph-refs/lib/Lib.dll"], libInputs);

        // Grouped plans can arrive in depset order. Canonicalize only that
        // mode so both permutations produce exactly the same contract bytes.
        var groupedOut = PathOf("grouped.contract.json");
        string? groupedBytes = null;
        foreach (var order in new[]
        {
            new[] { unused, lib, app, "DeclaredOnly.csproj" },
            new[] { app, lib, unused, "DeclaredOnly.csproj" },
        })
        {
            Select(new()
            {
                [groupedOut] = new
                {
                    Entries = new[] { "App.csproj" },
                    Projects = order,
                    Grouped = true,
                    ExternalProjects = order.Where(project => project != "App.csproj").ToDictionary(
                        project => project,
                        project => new { Framework = "net11.0", Implementation = project.Replace(".csproj", ".dll", StringComparison.Ordinal) }),
                },
            });
            var bytes = File.ReadAllText(groupedOut);
            var groupedContract = JsonNode.Parse(bytes)!;
            Assert.Equal(["App.csproj", "Lib.csproj", "Unused.csproj"],
                Keys(groupedContract, "Projects"));
            Assert.Equal(["Lib.csproj", "Unused.csproj"],
                Keys(groupedContract, "ExternalProjects"));
            if (groupedBytes is not null) Assert.Equal(groupedBytes, bytes);
            groupedBytes = bytes;
        }

        // Multiple partitions projected in one selection remain isolated.
        var appOut = PathOf("multi-app.contract.json");
        var libOut = PathOf("multi-lib.contract.json");
        Select(new()
        {
            [appOut] = Plan(app, [app, lib], new() { [lib] = new { external.Framework, external.Implementation } }),
            [libOut] = Plan(lib, [lib], new())
        });
        var appSelected = ReadJson(appOut);
        var libSelected = ReadJson(libOut);
        Assert.Equal(SdkVersion, appSelected["SdkVersion"]!.GetValue<string>());
        Assert.Equal(SdkVersion, libSelected["SdkVersion"]!.GetValue<string>());
        Assert.Equal(["Lib.csproj", "Lib.cs"],
            Inputs(libSelected, lib));
        Assert.Equal(["Lib.csproj"], Keys(libSelected, "PartitionReferences"));
        Assert.Equal(["App.csproj", "Lib.csproj"], Keys(appSelected, "PartitionReferences").Order().ToArray());
    }
}
