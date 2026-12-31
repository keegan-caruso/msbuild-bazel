internal sealed partial class Qualification
{
    private static void SelfTest()
    {
        using var directory = new TemporaryDirectory("applications-");
        string temp = directory.FullName;
        Reject(() => NewRoot(temp));
        var example = Fresh(Combine(temp, "examples/quickstart"));
        File.WriteAllText(Combine(example, "MODULE.bazel"), """local_path_override(module_name = "rules_msbuild", path = "../old",)""");
        File.WriteAllText(Combine(example, "BUILD.bazel"), "original");
        Fresh(Combine(example, "obj"));
        string copy = WorkspaceFixtures.QuickstartWorkspace(temp, Combine(temp, "copy"));
        WorkspaceFixtures.AddLayout(copy);
        Require(!Directory.Exists(Combine(copy, "obj")) && File.ReadAllText(Combine(copy, "MODULE.bazel")).Contains(Literal(temp)) &&
            File.ReadAllText(Combine(copy, "BUILD.bazel")).Contains("original\nmsbuild_layout("), "Quickstart workspace staging");
        new Qualification().CheckExport(temp, Reject);
        string project = Combine(temp, "descriptor.csproj");
        File.WriteAllText(project, "<Project><Target Name=\"Compile\" /></Project>");
        CheckDescriptor(project);
        foreach (string value in new[] { "<Project Sdk=\"Test\"/>", "<Project><Import Project=\"x\"/></Project>",
            "<Project><UsingTask /></Project>", "<Project><Target><Exec /></Target></Project>" })
        {
            File.WriteAllText(project, value);
            Reject(() => CheckDescriptor(project));
        }

        string output = Combine(temp, "App/bin/Release/net11.0");
        Directory.CreateDirectory(Combine(output, "wwwroot"));
        File.WriteAllText(Combine(output, "wwwroot/dotnet.js"), "runtime");
        string assets = Directory.CreateDirectory(Combine(temp, "assets/App/wwwroot")).FullName;
        File.WriteAllText(Combine(assets, "index.html"), "page");
        string staging = Combine(temp, "assets");
        void Stage(string site, string source, string destination)
        {
            Write(Combine(output, "App.staticwebassets.runtime.json"), new
            {
                ContentRoots = new[] { "/sandbox/App/wwwroot/" },
                Root = new { Children = new Dictionary<string, object> {
                    [destination] = new { Asset = new { ContentRootIndex = 0, SubPath = source } }
                } }
            });
            StageAssets(temp, Combine(temp, site), staging, temp);
        }
        Stage("site", "index.html", "index.html");
        Require(File.ReadAllText(Combine(temp, "site/index.html")) == "page" &&
            File.ReadAllText(Combine(temp, "site/dotnet.js")) == "runtime", "Missing static asset");
        Reject(() => Stage("escape", "../outside", "x"));
        Reject(() => Stage("target", "index.html", "../outside"));
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Combine(assets, "outside"), project);
            Reject(() => Stage("link", "outside", "x"));
        }

        if (!OperatingSystem.IsWindows())
        {
            var tools = Directory.CreateDirectory(Combine(temp, "tools")).FullName;
            List<string> sums = [];
            foreach (string name in new[] { "ArtifactTools", "Tooling", "BuildLauncher" })
            {
                string path = Combine(tools, name);
                File.WriteAllText(path, name);
                sums.Add(Digest(path) + "  " + name);
                File.WriteAllLines(Combine(tools, "SHA256SUMS"), sums);
                Require(VerifyTools(tools, "linux-x64") == (name == "BuildLauncher" ? name : "ArtifactTools"), name);
                File.AppendAllText(path, "tampered");
                Reject(() => VerifyTools(tools, "linux-x64"));
                File.WriteAllText(path, name);
            }
        }

        string log = Combine(temp, "native.json");
        string[] actions = ["MSBuildGraph", "MSBuildGraphBootstrap", "MSBuildSyncBootstrap", "MSBuildGraphRuntime",
            .. OperatingSystem.IsWindows() ? new[] { "MSBuildNativeLauncher", "MSBuildSyncPrepare", "DotnetSdkRuntime" } : ["MSBuildRunfilesMetadata"], "MSBuildLayout"];
        File.WriteAllLines(log, actions.Select(mnemonic => Literal(new { mnemonic,
            commandArgs = new[] { mnemonic switch { "MSBuildSyncPrepare" or "MSBuildGraphBootstrap" or "MSBuildSyncBootstrap" => "dotnet", "MSBuildLayout" or "MSBuildGraphRuntime" => "ArtifactTools", _ => "BuildLauncher" } } })));
        CheckActions(log, "BuildLauncher");
        File.AppendAllText(log, """{"mnemonic":"MSBuildGraph","commandArgs":["dotnet"]}""");
        Reject(() => CheckActions(log, "BuildLauncher"));
        Console.WriteLine("Passed editor isolation, asset paths and native command checks");
    }
}
