internal sealed partial class Scenario
{
    private const string SelectedJson = ".nuget/newtonsoft.json/13.0.3/lib/net6.0/Newtonsoft.Json.dll";

    private void NugetHierarchy()
    {
        const string nested = "Library/NuGet.Config", message = "Library/Message.cs";
        Write("NuGet.Config", """
            <configuration>
              <packageSources><clear/><add key="root" value="https://api.nuget.org/v3/index.json"/><add key="disabled" value="https://example.invalid/v3/index.json"/></packageSources>
              <disabledPackageSources><add key="disabled" value="true"/></disabledPackageSources>
              <packageSourceMapping><clear/><packageSource key="root"><package pattern="*"/></packageSource></packageSourceMapping>
            </configuration>
            """);
        Write(nested, """
            <configuration>
              <packageSources><clear/><add key="root" value="https://api.nuget.org/v3/index.json"/></packageSources>
              <packageSourceMapping><clear/><packageSource key="root"><package pattern="Newtonsoft.Json"/></packageSource></packageSourceMapping>
            </configuration>
            """);
        ReferenceJson(LibraryProject, "13.0.3");
        var manifest = UpdatePackages(Pair);
        Check(manifest["configDigests"]!.AsObject().Select(k => k.Key).ToHashSet().SetEquals(["NuGet.Config", nested]), "Config inventory");
        Check(manifest["packages"]!.AsArray().Any(p => (string?)p!["id"] == PackageId), PackageId);
        Write("mappings.json", """{"projectDefaults":{"referenceBoundary":true}}""");
        DeclarePackageSync(MappedPair + """, package_inputs=["Tests/Program.cs"]""");
        void Edit(string path, string suffix, Action verify)
        {
            string original = Read(path);
            Append(path, suffix);
            verify();
            Write(path, original);
        }
        if (!OperatingSystem.IsWindows())
        {
            Write("inferred.json", """{"projectDefaults":{"referenceBoundary":true,"properties":{"DisableTransitiveProjectReferences":"true"}}}""");
            Append("BUILD.bazel", $"""
                [msbuild_sync(name=name, {Pair},
                    srcs=glob(["App/*","Library/*","Tests/*","global.json","NuGet.Config"]),
                    package_lock="@nuget//:packages", mappings="inferred.json", infer_references=infer,
                ) for name, infer in [("full_sync",False),("inferred_sync",True)]]

                """);
            Bazel("run", "//:full_sync");
            string[] infer = ["run", "//:inferred_sync", "--action_env=RULES_MSBUILD_SYNC_PROFILE=1", "--remote_cache=", "--disk_cache="];
            Contains(Bazel([..infer, "--", "--check"]), "\"compilations\":0");
            Edit(message, "\npublic class InferredApi {}\n", () =>
            {
                Bazel([..infer, $"--execution_log_json_file={Temp}/edit-sync.json", "--", "--check"]);
                Check(!Read($"{Temp}/edit-sync.json").Contains("MSBuildSyncPrepare"), "Compile content reran inferred Sync");
            });
            Write("Library/Added.cs", "class NewInput {}\n");
            Contains(Fails([..infer, "--", "--check"]), "graph.generated.json is stale");
            Delete("Library/Added.cs");
            Bazel([..infer, "--", "--check"]);
            var original = Read(LibraryProject);
            Replace(LibraryProject, "</Project>", "<PropertyGroup><ProduceReferenceAssembly>false</ProduceReferenceAssembly></PropertyGroup></Project>");
            Contains(Fails("build", "//:inferred_sync"), "Reference inference requires reviewed SDK projects");
            Write(LibraryProject, original);
        }

        PackageSync(false);
        DeclarePackageTest();
        Append("BUILD.bazel", """
            app_graph(name="cached", cache_restore=True, profile_build=True, linux_stable_paths=False)
            app_graph(name="parts", cache_restore=True, linux_stable_paths=False, partitions={
                "app":["App/App.csproj"], "tests":["Tests/Tests.csproj"], "library":["Library/Library.csproj"],
            })

            """);
        Bazel("test", "//:test", "--remote_cache=", "--disk_cache=", "--test_output=errors");
        CachedPackages("initial", 1);
        PartitionedPackages(true);
        Edit("App/Program.cs", "// change the application\n", () => PartitionedPackages(false));
        Edit(message, "public class SourceEdit {}\n", () => CachedPackages("source-edit", 0));
        Edit("Tests/Program.cs", "// package input changed\n", () => CachedPackages("package-input", 1));
        Edit(LibraryLock, "\n", () => { PackageSync(false); CachedPackages("lock-edit", 1); });

        string project = Read(LibraryProject);
        Replace(LibraryProject, "Include=\"Newtonsoft.Json\"", "Include=\"Newtonsoft.Json\" GeneratePathProperty=\"true\"");
        PackageSync(false);
        CachedPackages("exposed", 1);
        Write(LibraryProject, project);
        PackageSync(false);

        string config = Read(nested);
        Replace(nested, "pattern=\"Newtonsoft.Json\"", "pattern=\"Unmatched.*\"");
        RejectUpdate("NU1100", LibraryLock, Contract);
        Write(nested, config);
        Edit(nested, "<!-- changed -->\n", () => Contains(Fails("run", "//:update_packages", "--", "--check"), "NuGet locks are stale"));
        Copy("NuGet.Config", $"{Scratch}/ambient.config");
        Write("Directory.Build.props", $"<Project><PropertyGroup><RestoreConfigFile>{Scratch}/ambient.config</RestoreConfigFile></PropertyGroup></Project>");
        RejectUpdate("configuration outside the workspace", LibraryLock);
    }

    private JsonNode[] PackageActions(string target, string row, int restores, params string[] flags)
    {
        string log = $"{Temp}/{row}.json";
        Bazel(["build", "//:" + target, ..flags, "--remote_cache=", "--disk_cache=", "--repository_disable_download", $"--execution_log_json_file={log}"]);
        var actions = Actions(log);
        Check(actions.Count(a => (string?)a["mnemonic"] == "MSBuildGraphRestore") == restores, row);
        return actions;
    }

    private void CachedPackages(string row, int restores)
    {
        var actions = PackageActions("cached", row, restores);
        Check(actions.All(a => (string?)a["mnemonic"] != "MSBuildSdkDigest") && actions.Count(a => (string?)a["mnemonic"] == "MSBuildGraph") == 1, row);
        foreach (var a in actions.Where(a => (string?)a["mnemonic"] is "MSBuildGraph" or "MSBuildGraphRestore"))
            Check(!a["inputs"]!.AsArray().Any(i => i!["path"]!.ToString().EndsWith(".sdk.sha256", StringComparison.Ordinal)), row);

        const string restore = "bazel-bin/cached_restore.restore/", selected = restore + SelectedJson;
        const string package = restore + ".nuget/newtonsoft.json/13.0.3", destination = "Tests/bin/Release/net11.0/Newtonsoft.Json.dll";
        const string runtime = "bazel-bin/cached.graph/workspace/" + destination;
        Check(File.Exists(selected) && File.Exists(Path.ChangeExtension(selected, ".xml")), row);
        Check((string?)Json(Contract)["Projects"]!["Tests/Tests.csproj"]!["Configurations"]![0]!["DependencyCopies"]![destination] == SelectedJson, row);
        Check(new FileInfo(runtime).LinkTarget == null && Hash(runtime) == Hash(selected), row);
        var report = Json("bazel-bin/cached.graph/report.json").AsObject();
        var ops = report["operations"]!.AsObject();
        Check((int)report["evaluatedProjects"]! > 0 && !report.ContainsKey("snapshotSeconds") && !ops.ContainsKey("sdkHash"), row);
        bool exposed = row == "exposed";
        Check(Directory.Exists(package + "/lib/net45") == exposed && Directory.EnumerateFiles(package, "*.nupkg").Any() == exposed, row);
        if (exposed) Check(ops.ContainsKey("packageCopy") && !ops.ContainsKey("packageLink"), row);
        else
        {
            const UnixFileMode writable = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
            var op = !OperatingSystem.IsWindows() && (File.GetUnixFileMode(selected) & writable) == 0 ? "packageLink" : "packageCopy";
            Check((long)ops[op]!["bytes"]! >= new FileInfo(selected).Length, row);
        }
    }

    private void PartitionedPackages(bool initial)
    {
        var actions = PackageActions("parts", initial ? "parts-initial" : "parts-edit", initial ? 1 : 0, "--action_env=NUGET_XMLDOC_MODE=skip", "--output_groups=+workspace");
        List<string> labels = [];
        foreach (var a in actions.Where(a => (string?)a["mnemonic"] == "MSBuildGraph"))
        {
            string label = a["targetLabel"]!.ToString().Split(':').Last();
            labels.Add(label);
            var paths = a["inputs"]!.AsArray().Select(i => i!["path"]!.ToString()).ToArray();
            Check(!paths.Any(p => p.EndsWith("newtonsoft.json.13.0.3.nupkg", StringComparison.OrdinalIgnoreCase)), label);
            var projects = paths.Where(p => p.Contains("parts_restore.restore/") && p.Contains("/obj/"))
                .Select(p => p.Split("/obj/")[0].Split('/').Last()).ToHashSet();
            string suffix = label.Split("__").Last();
            Check(projects.SetEquals([char.ToUpperInvariant(suffix[0]) + suffix[1..]]), label);
            Check(paths.Any(p => p.Contains("parts_restore.restore/.nuget/newtonsoft.json/")), label);
        }
        string[] expected = initial ? ["parts__app", "parts__library", "parts__tests"] : ["parts__app"];
        Check(labels.Order().SequenceEqual(expected), string.Join(", ", labels));
        if (!initial) return;
        string file = "bazel-bin/parts_restore.restore/" + SelectedJson;
        Check(File.Exists(file) && !File.Exists(Path.ChangeExtension(file, ".xml")), file);
        Check(FileHashes("bazel-bin/parts.graph/workspace").SequenceEqual(FileHashes("bazel-bin/cached.graph/workspace")), "Partition parity");
    }
}
