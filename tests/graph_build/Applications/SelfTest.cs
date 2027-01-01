internal sealed partial class Qualification
{
    private static void SelfTest()
    {
        using var directory = new TemporaryDirectory("applications-");
        string temp = directory.FullName;
        if (!OperatingSystem.IsWindows())
        {
            string outputLog = Combine(temp, "terminal.log");
            using var watch = new PseudoTerminal(new ProcessStartInfo("/bin/sh",
                ["-c", "test -t 0 && echo ready && read -r value && echo \"$value\" && echo diagnostic >&2"]), outputLog);
            Require(SpinWait.SpinUntil(() => File.Exists(outputLog) && new FileInfo(outputLog).Length > 0, 5000),
                "Watch terminal did not start");
            watch.Send("payload\n"u8);
            Require(watch.Child.WaitForExit(5000) && watch.Child.ExitCode == 0 &&
                File.ReadAllLines(outputLog) is ["ready", "payload", "diagnostic"], "Expected terminal input and combined watch log");
            using var launcher = new PseudoTerminal(new ProcessStartInfo("/bin/sh",
                ["-c", "test -t 0 && test -t 1 && read -r value && echo \"received:$value\" >/dev/tty"]));
            launcher.Send("interactive\n"u8);
            string transcript = launcher.WaitForTranscript(5000);
            Require(launcher.Child.ExitCode == 0 && transcript.Contains("received:interactive"),
                $"Missing controlling terminal ({launcher.Child.ExitCode}): {transcript}");
        }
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

        string log = Combine(temp, "actions.json");
        string dotnet = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string Action(string mnemonic, params string[] arguments) => Literal(new { mnemonic, commandArgs = (string[])[dotnet, .. arguments] });
        File.WriteAllLines(log, [
            Action("MSBuildGraph", "ArtifactTools.dll", "graph"),
            Action("MSBuildGraphBootstrap", "exec", "MSBuild.dll"),
            Action("MSBuildSyncBootstrap", "exec", "MSBuild.dll"),
            Action("MSBuildRunnerBootstrap", "exec", "MSBuild.dll"),
            Action("MSBuildGraphRuntime", "ArtifactTools.dll", "graph-output"),
            Action("MSBuildSyncPrepare", "ProjectSync.dll", "prepare"),
            Action("MSBuildLayout", "ArtifactTools.dll", "layout"),
            .. OperatingSystem.IsWindows() ? new[] {
                Action("MSBuildWindowsLauncher", "ArtifactTools.dll", "install"),
                Action("MSBuildWindowsLauncherRuntime", "ArtifactTools.dll", "layout")
            } : [Action("MSBuildRunfilesMetadata", "ArtifactTools.dll", "metadata")]
        ]);
        CheckActions(log);
        File.AppendAllText(log, Action("MSBuildGraph", "wrong.dll", "graph"));
        Reject(() => CheckActions(log));
        Console.WriteLine("Passed editor isolation, asset paths and managed command checks");
    }
}
