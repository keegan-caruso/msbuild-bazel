internal sealed partial class Scenario
{
    private void DirectProbe(string name)
    {
        Directory.CreateDirectory(Consumer);
        Directory.SetCurrentDirectory(Consumer);
        if (name is "graph_framework" or "graph_paths")
        {
            Copy(Path.Combine(runfiles, "global.json"), "global.json");
            Environment.SetEnvironmentVariable("DOTNET_ROOT", HostSdk);
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", HostDotnet);
        }
        switch (name)
        {
            case "evaluation_reuse": WorkerProbe(true); break;
            case "evaluation_transfer": WorkerProbe(false); break;
            case "design_time": DesignTime(); break;
            case "graph_static_restore": StaticRestore(); break;
            case "graph_executable_probe":
                ProbeLauncher(Path.Combine(runfiles, "tests/suites/smoke_test" + (Windows ? ".exe" : "")),
                    Directory.GetParent(runfiles)!.FullName, Env("RUNFILES_MANIFEST_FILE"));
                break;
            case "graph_executable_launcher": Launcher(); break;
            case "graph_framework": FrameworkReferences(); break;
            case "graph_paths": LinuxPaths(); break;
            default: throw new ArgumentException(name);
        }
    }

    private void Execute(string name)
    {
        if (Env("INTEGRATION_STEPS") is string { Length: > 0 } plan)
        {
            WindowsSdk();
            foreach (var step in JsonNode.Parse(plan)!.AsArray())
            {
                if (step!["absent"] is { } absent) Check(!File.Exists(absent.ToString()), $"Unexpected {absent}");
                else if (step["write"] is { } path) Write(path.ToString(), step["text"]!.ToString());
                else if (step["delete"] is { } file) Delete(file.ToString());
                else
                {
                    var args = step["args"]!.Deserialize<string[]>()!;
                    var spawns = step["spawns"]?.Deserialize<Dictionary<string, int>>();
                    var log = Path.Combine(Scratch, "step-execution.json");
                    var output = Nested(spawns is null ? args : [args[0], "--execution_log_json_file=" + log, .. args[1..]],
                        failure: (bool?)step["failure"] == true);
                    foreach (string text in step["contains"]?.Deserialize<string[]>() ?? []) Contains(output, text);
                    if (step["file"] is { } expected) Check(File.Exists(expected.ToString()), $"Missing {expected}");
                    if (spawns is not null)
                    {
                        var actions = Actions(log);
                        foreach (var (mnemonic, count) in spawns)
                        {
                            var actual = actions.Count(action => (string?)action["mnemonic"] == mnemonic);
                            Check(actual == count, $"Expected {count} {mnemonic} actions, got {actual}");
                        }
                    }
                }
            }
            return;
        }
        if (name.EndsWith("_remote", StringComparison.Ordinal))
        {
            Remote(name[..^7].ToUpperInvariant());
            return;
        }
        if (Env("GRAPH_PROBE") is { Length: > 0 } probe)
        {
            GraphProbe(probe);
            return;
        }
        switch (name)
        {
            case "api_examples": ApiExamples(); break;
            case "arcade_sdk": ArcadeSdk(); break;
            case "aspnet_runtime": AspnetRuntime(); break;
            case "cached_sync": CachedSync(); break;
            case "catalog_web": CatalogWeb(); break;
            case "compiler_inputs": CompilerInputs(); break;
            case "cross_os_execution": CrossOsExecution(); break;
            case "dynamic_sources": DynamicSources(); break;
            case "external_projects": ExternalProjects(); break;
            case "project_groups": ProjectGroups(); break;
            case "providers": Providers(); break;
            case "group_qualification": GroupQualification(); break;
            case "group_builds": GroupBuilds(); break;
            case "group_recovery": GroupRecovery(); break;
            case "group_sdk_change": GroupSdkChange(); break;
            case "locked_group_builds": LockedGroupBuilds(); break;
            case "shared_group_sources": SharedGroupSources(); break;
            case "execution_requirements": ExecutionRequirements(); break;
            case "graph_layouts": GraphLayouts(); break;
            case "group_restore": GroupRestore(); break;
            case "il_sdk": IlSdk(); break;
            case "init": Init(); break;
            case "init_tests": InitTests(); break;
            case "native_preparation": NativePreparation(); break;
            case "native_sdk": NativeSdk(); break;
            case "notargets": Notargets(); break;
            case "nuget_configured": NugetConfigured(); break;
            case "nuget_graph": NugetGraph(); break;
            case "nuget_hierarchy": NugetHierarchy(); break;
            case "nuget_sdks": NugetSdks(); break;
            case "nuget_shared_projects": NugetSharedProjects(); break;
            case "nuget_update": NugetUpdate(); break;
            case "pack_publish_hooks": PackPublishHooks(); break;
            case "generated_package": GeneratedPackage(); break;
            case "package_locks": PackageLocks(); break;
            case "package_sdks": PackageSdks(); break;
            case "package_copies": PackageCopies(); break;
            case "preparation": Preparation(); break;
            case "restore_inputs": RestoreInputs(); break;
            case "runtime_lock": RuntimeLock(); break;
            case "runtime_repository": RuntimeRepositoryTests(); break;
            case "sdk_extension": SdkExtensionTests(); break;
            case "sdk_lock": SdkLock(); break;
            case "sdk_policy": SdkPolicy(); break;
            case "sdk_versions": SdkVersions(); break;
            case "sdk_web": SdkWeb(); break;
            case "solutions": Solutions(); break;
            case "source_globs": SourceGlobs(); break;
            case "source_sdk": SourceSdk(); break;
            case "traversal": Traversal(); break;
            case "traversal_contracts": TraversalContracts(); break;
            case "visual_basic": VisualBasic(); break;
            case "windows_archives": WindowsArchivesTests(); break;
            case "worker_sdk": WorkerSdk(); break;
            case "workspace_sdk": WorkspaceSdk(); break;
            default: throw new ArgumentException(name);
        }
    }
}
