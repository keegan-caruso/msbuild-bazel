using System.Reflection.PortableExecutable;

internal sealed partial class Qualification
{
    private static string Binary(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    private static string VerifyTools(string tools, string rid)
    {
        string[] sums = File.ReadAllLines(Combine(tools, "SHA256SUMS"));
        string launcher = File.Exists(Combine(tools, Binary("BuildLauncher"))) ? "BuildLauncher" : "ArtifactTools";
        var names = new HashSet<string> { Binary("ArtifactTools"), Binary(launcher) };
        if (File.Exists(Combine(tools, Binary("Tooling"))))
            names.Add(Binary("Tooling"));
        Require(sums.Length == names.Count && Directory.EnumerateFileSystemEntries(tools).Select(GetFileName)
            .ToHashSet().SetEquals(names.Append("SHA256SUMS")), "Unexpected native bundle contents");
        foreach (string name in names)
        {
            string path = Combine(tools, name), digest = Digest(path);
            Require(sums.Contains(digest + "  " + name) || sums.Contains(digest + " *" + name), "Invalid checksum for " + name);
            if (OperatingSystem.IsWindows())
            {
                using var pe = new PEReader(File.OpenRead(path));
                var machine = rid switch { "win-x64" => Machine.Amd64, "win-arm64" => Machine.Arm64, _ => throw new ArgumentException(rid) };
                Require(pe.PEHeaders.CoffHeader.Machine == machine, "Wrong architecture for " + name);
            }
        }
        return launcher;
    }

    private static void CheckActions(string log, string launcher)
    {
        var actions = RecoveryTools.ExecutionLog(log, [], ["mnemonic", "commandArgs"])
            .GroupBy(a => (string)a["mnemonic"]!)
            .ToDictionary(g => g.Key, g => g.Select(a => GetFileNameWithoutExtension((string)a["commandArgs"]![0]!)).ToHashSet());
        void Expect(string name, string? tool)
        {
            Require(tool == null ? !actions.ContainsKey(name) : actions.TryGetValue(name, out var set) && set.SetEquals([tool]),
                $"Unexpected execution of {name}, expected {tool ?? "none"} in {log}");
        }
        Expect("MSBuildGraph", launcher);
        Expect("MSBuildGraphRuntime", "ArtifactTools");
        Expect("MSBuildGraphBootstrap", "dotnet");
        Expect("MSBuildSyncBootstrap", "dotnet");
        Expect("MSBuildLayout", "ArtifactTools");
        Expect("MSBuildRunnerBootstrap", null);
        Expect("DotnetSdkRuntime", OperatingSystem.IsWindows() && launcher == "BuildLauncher" ? launcher : null);
        if (OperatingSystem.IsWindows())
        {
            Expect("MSBuildNativeLauncher", launcher);
            Expect("MSBuildSyncPrepare", "dotnet");
            Expect("MSBuildShellLauncher", null);
        }
        else Expect("MSBuildRunfilesMetadata", launcher);
    }

    private void Native(string directory, string tools, string rid, Options options)
    {
        bool released = options.Flag("released"), windows = OperatingSystem.IsWindows();
        string? archive = options.Value("archive");
        options.Paths(0);
        Require(!released || archive == null, "Choose --released or --archive");
        string root = NewRoot(directory);
        for (var parent = Directory.GetParent(root); parent != null; parent = parent.Parent)
            Require(!Path.Exists(Combine(parent.FullName, ".git")), "Use a fresh directory outside Git for byte parity");
        tools = Resolved(tools);
        string launcher = VerifyTools(tools, rid);
        string workspace = Combine(root, "app"), outputBase = Combine(root, "base");
        CopyTree(Combine(Rules, "examples/quickstart"), workspace, excludeBuildOutputs: true);
        string module = Combine(workspace, "MODULE.bazel"), build = Combine(workspace, "BUILD.bazel");
        string text = File.ReadAllText(module).Replace("\"../msbuild-bazel\"", Literal(Rules));
        File.WriteAllText(module, text[..text.IndexOf("dotnet.sdk(", StringComparison.Ordinal)] + Declaration +
            text[text.IndexOf("use_repo(", StringComparison.Ordinal)..]);
        // The legacy native-only probe cannot use the managed project selector.
        var declarations = File.ReadAllText(build);
        if (launcher == "BuildLauncher")
        {
            foreach (var project in new[] { "App", "Tests" })
                declarations = declarations.Replace($"project = \"{project}/{project}.csproj\"",
                    $"assembly = \"{project}/bin/Release/net11.0/{project}.dll\"");
        }
        File.WriteAllText(build, "load(\"@rules_msbuild//msbuild:defs.bzl\", \"msbuild_layout\", \"msbuild_sync\")\n" + declarations +
            "\nmsbuild_layout(name=\"layout\", paths={\"global.json\": \"sdk.json\"})\n" +
            "msbuild_sync(name=\"sync\", projects=[\"App/App.csproj\", \"Tests/Tests.csproj\"])\n");
        bool managed = true;
        Dictionary<string, string> environment = [];
        void Invoke(string command, params string[] args)
        {
            string[] flags = managed && command != "shutdown" ? ["--@rules_msbuild//msbuild:native_helpers=false"] : [];
            Run(workspace, ["--output_base=" + outputBase, command, .. flags, .. args], environment: environment);
        }
        Dictionary<string, string> Check(string mode)
        {
            List<string> targets = ["//:app", "//:tests", "//:layout", "//:sync"];
            if (!windows) targets.Add("//:split_app");
            else if (!managed) targets.Add("//:cached");
            Invoke("build", [.. targets, "--execution_log_json_file=" + Combine(root, mode + ".json"), "--jobs=2"]);
            Invoke("run", "//:sync", "--", "--check");
            Invoke("test", "//:tests", "--test_output=errors");
            Invoke("run", "//:app");
            if (!windows) Invoke("run", "//:split_app");
            else if (!managed)
            {
                Invoke("run", "//:app", "--", "both \" and ' quotes");
                Invoke("run", "//:cached");
                Invoke("run", "//:cached", "--", "--check");
            }
            string output = Combine(workspace, "bazel-bin");
            Require(Digest(Combine(output, "layout.layout/sdk.json")) == Digest(Combine(workspace, "global.json")), "Layout mismatch");
            string[] names = ["App.dll", "Library.dll", "Tests.dll"];
            // Runfiles can be links to DLLs. Hash those files without traversing directory links.
            IEnumerable<string> Assemblies(string folder)
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*.dll"))
                    if (names.Contains(GetFileName(file))) yield return file;
                foreach (var child in Directory.EnumerateDirectories(folder))
                    if (new DirectoryInfo(child).LinkTarget == null)
                        foreach (var file in Assemblies(child)) yield return file;
            }
            var files = Assemblies(output).ToDictionary(f => GetRelativePath(output, f), Digest);
            Require(names.All(n => files.Keys.Any(k => GetFileName(k) == n)), "Missing managed assemblies");
            return files;
        }
        try
        {
            if (!windows)
                Replace(Combine(workspace, "App/App.csproj"), "</PropertyGroup>", "<UseAppHost>false</UseAppHost></PropertyGroup>");
            Invoke("run", "//:sync");
            if (!windows)
            {
                File.AppendAllText(build, """
                    load(":graph.generated.bzl", "app_graph")
                    app_graph(name="split", split_outputs=True)
                    msbuild_graph_binary(name="split_app", graph=":split", project="App/App.csproj", native_runfiles=True)
                    """);
            }
            var baseline = Check("managed");
            var layout = RecoveryTools.ExecutionLog(Combine(root, "managed.json"), ["MSBuildLayout"], ["commandArgs"]).Single();
            Require(GetFileName((string)layout["commandArgs"]![1]!) == "ArtifactTools.dll", "Expected managed ArtifactTools");
            managed = false;
            if (archive != null)
            {
                File.AppendAllText(module, $"""

                    native_tools_archive = use_repo_rule("@rules_msbuild//msbuild:extensions.bzl", "native_tools_archive")
                    native_tools_archive(name="native", runtime_identifier={Literal(rid)}, urls=[{Literal(new Uri(Resolved(archive)).AbsoluteUri)}], sha256="{Digest(archive)}")
                    register_toolchains("@native//:tools", "@native//:tools_target")
                    """);
            }
            else if (!released)
            {
                string name = Binary("ArtifactTools");
                File.Copy(Combine(tools, name), Combine(workspace, name));
                File.WriteAllText(build, "load(\"@rules_msbuild//msbuild:defs.bzl\", \"msbuild_native_tools\")\n" +
                    File.ReadAllText(build) + $"\nmsbuild_native_tools(name=\"tools\", runtime_identifier={Literal(rid)}, artifact_tools={Literal(name)})\n");
                File.AppendAllText(module, "\nregister_toolchains(\"//:tools\", \"//:tools_target\")\n");
            }
            if (windows)
            {
                Invoke("shutdown");
                string system = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                environment["PATH"] = Combine(system, "System32") + PathSeparator + system;
                environment["BAZEL_SH"] = Combine(root, "missing-bash.exe");
                environment["DOTNET_ROOT"] = environment["RULES_MSBUILD_DOTNET_ROOT"] = null!;
                File.AppendAllText(build, "\nmsbuild_sync(name=\"cached\", projects=[\"App/App.csproj\", \"Tests/Tests.csproj\"], srcs=glob([\"**/*.cs\", \"**/*.csproj\", \"global.json\"]))\n");
            }
            var native = Check("native");
            Require(native.OrderBy(p => p.Key).SequenceEqual(baseline.OrderBy(p => p.Key)), "Assembly paths or bytes differ");
            if (released)
            {
                string fetched = Directory.EnumerateDirectories(Combine(outputBase, "external"), "*+released_tools+*")
                    .Single(d => File.Exists(Combine(d, "RID")));
                Require(File.ReadAllText(Combine(fetched, "RID")).Trim() == rid, "Unexpected execution platform");
                foreach (string file in Directory.GetFiles(tools))
                    Require(Digest(file) == Digest(Combine(fetched, GetFileName(file))), "Published tool mismatch for " + file);
            }
            CheckActions(Combine(root, "native.json"), launcher);
            Console.WriteLine($"Matched {native.Count} assembly paths and verified native actions.");
        }
        finally { Invoke("shutdown"); }
    }
}
