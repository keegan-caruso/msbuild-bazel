using System.CommandLine;

namespace RulesMSBuild.ProjectSync;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            Environment.SetEnvironmentVariable(CppHelperBinding.RestorePhase, null);
            return await Execute(args, preparation: null);
        }
        finally
        {
            SyncFiles.Report();
        }
    }

    private static async Task<int> Execute(string[] args, PreparedWorkspace? preparation)
    {
        var root = CliHost.CreateRoot("Synchronize MSBuild projects into Bazel graph contracts and Starlark declarations.");

        if (preparation is null)
        {
            AddRuntimeCommand("runtime-sync", "Generate the standalone runtime contract and its input trees.", (sdk, request) => RuntimeSync.Run(sdk, request));
            AddRuntimeCommand("runtime-project", "Project the standalone runtime's managed source closure.", (sdk, request) => RuntimeSync.Run(sdk, request, projectOnly: true));
            AddRuntimeCommand("runtime-qualify", "Qualify the standalone runtime graph against its projected Build inputs.", RuntimeSync.Qualify);

            void AddRuntimeCommand(string name, string description, Action<string, string> run)
            {
                var runtime = CliHost.CreateCommand(name, description);
                var sdkArgument = new Argument<string>("sdk-directory");
                var request = new Argument<string>("request");
                runtime.Add(sdkArgument);
                runtime.Add(request);
                runtime.SetAction(parseResult =>
                {
                    using var profile = SyncProfile.Measure("sync-total");
                    using var sdk = ConfigureSdk(parseResult.GetRequiredValue(sdkArgument));
                    run(sdk.Path, parseResult.GetRequiredValue(request));
                    return 0;
                });
                root.Add(runtime);
            }

            var init = CliHost.CreateCommand("init", "Initialize a Bazel MSBuild workspace.", passthrough: true);
            var initWorkspace = new Argument<string>("workspace");
            var initSdk = new Argument<string>("sdk-directory");
            init.Add(initWorkspace);
            init.Add(initSdk);
            init.SetAction(async (parseResult, _) =>
            {
                using var profile = SyncProfile.Measure("sync-total");
                using var sdkDirectory = ConfigureSdk(parseResult.GetRequiredValue(initSdk));
                await WorkspaceInit.Run(
                    WorkspaceView.PhysicalPath(parseResult.GetRequiredValue(initWorkspace)),
                    sdkDirectory.Path,
                    parseResult.UnmatchedTokens.ToArray());
                return 0;
            });
            root.Add(init);

            var update = CliHost.CreateCommand("update", "Refresh generated locks and graph declarations.", passthrough: true);
            var updateWorkspace = new Argument<string>("workspace");
            var updateSdk = new Argument<string>("sdk-directory");
            var updateMode = new Argument<string>("mode");
            var updateAction = new Argument<string>("action");
            update.Add(updateWorkspace);
            update.Add(updateSdk);
            update.Add(updateMode);
            update.Add(updateAction);
            update.SetAction(parseResult =>
            {
                using var profile = SyncProfile.Measure("sync-total");
                using var sdkDirectory = ConfigureSdk(parseResult.GetRequiredValue(updateSdk));
                WorkspaceUpdate.Run(
                    WorkspaceView.PhysicalPath(parseResult.GetRequiredValue(updateWorkspace)),
                    sdkDirectory.Path,
                    parseResult.GetRequiredValue(updateMode) == "packages",
                    parseResult.GetRequiredValue(updateAction) == "upgrade",
                    parseResult.UnmatchedTokens.ToArray());
                return 0;
            });
            root.Add(update);

            var publish = CliHost.CreateCommand("publish", "Publish cached sync declarations into a workspace.", passthrough: true);
            var preparedDir = new Argument<string>("prepared");
            var workspaceDir = new Argument<string>("workspace");
            var publishCheck = new Option<bool>("--check") { Description = "Fail if published files differ from the workspace." };
            publish.Add(preparedDir);
            publish.Add(workspaceDir);
            publish.Add(publishCheck);
            publish.SetAction(parseResult =>
            {
                if (parseResult.UnmatchedTokens.Count > 0)
                {
                    throw new ArgumentException("Prepared sync accepts only --check; change configuration in the Bazel target");
                }
                PreparedSync.Publish(
                    parseResult.GetRequiredValue(preparedDir),
                    parseResult.GetRequiredValue(workspaceDir),
                    parseResult.GetValue(publishCheck));
                return 0;
            });
            root.Add(publish);

            root.Add(NuGetUpdate.CreateCommand());

            var prepare = CliHost.CreateCommand("prepare", "Stage declared sync sources and run cached synchronization.", passthrough: true);
            var sourcesArg = new Argument<string>("sources");
            var outputArg = new Argument<string>("output");
            var stageArg = new Argument<string>("stage");
            var inputsArg = new Argument<string>("inputs");
            var mappingsArg = new Argument<string>("mappings");
            var sdkArg = new Argument<string>("sdk");
            prepare.Add(sourcesArg);
            prepare.Add(outputArg);
            prepare.Add(stageArg);
            prepare.Add(inputsArg);
            prepare.Add(mappingsArg);
            prepare.Add(sdkArg);
            prepare.SetAction(async (parseResult, _) =>
            {
                using var profile = SyncProfile.Measure("sync-total");
                using var preparedWorkspace = new PreparedWorkspace();
                var configured = preparedWorkspace.Configure([
                    parseResult.GetRequiredValue(sourcesArg),
                    parseResult.GetRequiredValue(outputArg),
                    parseResult.GetRequiredValue(stageArg),
                    parseResult.GetRequiredValue(inputsArg),
                    parseResult.GetRequiredValue(mappingsArg),
                    parseResult.GetRequiredValue(sdkArg),
                    .. parseResult.UnmatchedTokens
                ]);
                return await Execute(configured, preparedWorkspace);
            });
            root.Add(prepare);
        }

        var workspace = new Argument<string>("workspace") { Description = "Workspace directory." };
        var sdkDirectoryArg = new Argument<string>("sdk-directory") { Description = "MSBuild SDK directory." };
        var projectsArg = new Argument<string[]>("projects")
        {
            Description = "Workspace-relative entry project or solution paths.",
            Arity = ArgumentArity.OneOrMore
        };
        CliHost.RejectUnknownOptions(projectsArg);
        var checkOpt = new Option<bool>("--check");
        var contractOnlyOpt = new Option<bool>("--contract-only");
        var partitionReportOpt = new Option<bool>("--partition-report");
        var packageBuildOpt = new Option<bool>("--package-build");
        var inferReferencesOpt = new Option<bool>("--infer-references");
        var compileMembershipOpt = new Option<bool>("--compile-membership");
        var resolveReferencesOpt = new Option<bool>("--resolve-references");
        var packageInputOpt = new Option<string[]>("--package-input")
        {
            DefaultValueFactory = _ => []
        };
        var configurationOpt = new Option<string>("--configuration")
        {
            DefaultValueFactory = _ => "Release"
        };
        var frameworkOpt = new Option<string?>("--framework");
        var inputsOpt = new Option<string?>("--inputs");
        var runfilesOpt = new Option<string?>("--runfiles");
        var mappingsOpt = new Option<string?>("--mappings");
        var groupPlanOpt = new Option<string?>("--group-plan");

        root.Add(workspace);
        root.Add(sdkDirectoryArg);
        root.Add(projectsArg);
        root.Add(checkOpt);
        root.Add(contractOnlyOpt);
        root.Add(partitionReportOpt);
        root.Add(packageBuildOpt);
        root.Add(inferReferencesOpt);
        root.Add(compileMembershipOpt);
        root.Add(resolveReferencesOpt);
        root.Add(packageInputOpt);
        root.Add(configurationOpt);
        root.Add(frameworkOpt);
        root.Add(inputsOpt);
        root.Add(runfilesOpt);
        root.Add(mappingsOpt);
        root.Add(groupPlanOpt);

        root.SetAction(parseResult =>
        {
            var workspacePath = parseResult.GetRequiredValue(workspace);
            var sdkPath = parseResult.GetRequiredValue(sdkDirectoryArg);
            var projects = parseResult.GetRequiredValue(projectsArg);
            var configuration = ValidateSimpleName("--configuration", parseResult.GetRequiredValue(configurationOpt));
            var framework = parseResult.GetValue(frameworkOpt) is { } frameworkVal ? ValidateSimpleName("--framework", frameworkVal) : "";
            var packageInputs = (parseResult.GetValue(packageInputOpt) ?? []).Select(WorkspaceView.Safe).ToArray();
            var inputs = parseResult.GetValue(inputsOpt) is { } inputsVal ? Path.GetFullPath(inputsVal) : null;
            var runfiles = parseResult.GetValue(runfilesOpt) is { } runfilesVal ? Path.GetFullPath(runfilesVal) : null;
            var mappings = parseResult.GetValue(mappingsOpt) is { } mappingsVal ? Path.GetFullPath(mappingsVal, Path.GetFullPath(workspacePath)) : null;

            using var profile = preparation is null ? SyncProfile.Measure("sync-total") : null;
            using var sdkDirectory = ConfigureSdk(sdkPath);
            var rootPath = WorkspaceView.PhysicalPath(workspacePath);
            // Consume the runner setting before MSBuild imports environment variables as properties.
            var singleNode = Environment.GetEnvironmentVariable("RULES_MSBUILD_GRAPH_SINGLE_NODE") == "1";
            Environment.SetEnvironmentVariable("RULES_MSBUILD_GRAPH_SINGLE_NODE", null);
            var contractOnly = parseResult.GetValue(contractOnlyOpt);
            if (contractOnly && preparation is null)
            {
                throw new InvalidDataException("Contract-only output requires prepared Sync");
            }
            var packageBuild = parseResult.GetValue(packageBuildOpt);
            var inferReferences = parseResult.GetValue(inferReferencesOpt);
            var compileMembership = parseResult.GetValue(compileMembershipOpt);
            var resolveReferences = parseResult.GetValue(resolveReferencesOpt);
            var partitionReport = parseResult.GetValue(partitionReportOpt);
            if (compileMembership && (preparation is null || packageBuild || inferReferences || resolveReferences ||
                partitionReport || packageInputs.Length != 0 || mappings is not null ||
                projects.Any(project => !project.EndsWith(".csproj", StringComparison.Ordinal))))
            {
                throw new InvalidDataException("Compile membership requires prepared package-free Sync without mappings");
            }
            preparation?.ProjectSources(rootPath, packageBuild, inferReferences || compileMembership);
            var groupPlan = parseResult.GetValue(groupPlanOpt) is { } groupPlanFile
                ? ProjectGroupPlan.Read(groupPlanFile, projects, preparation ??
                    throw new InvalidDataException("Project groups require prepared Sync"))
                : null;
            var staging = !packageBuild ? WorkspaceStagingMode.Evaluation :
                preparation is null ? WorkspaceStagingMode.PackageCopy : WorkspaceStagingMode.PreparedPackage;
            using var view = SyncProfile.Run("producer-bindings", () => WorkspaceView.Create(
                rootPath,
                inputs,
                runfiles,
                staging));
            if (view.HasIncompleteGraphBindings)
            {
                throw new InvalidDataException("Sync requires complete tool layouts in msbuild_sync bindings");
            }
            if (compileMembership && (view.DefaultPackageLock is not null || view.Labels.Count != 0 || view.GraphBindingLabels.Count != 0))
            {
                throw new InvalidDataException("Compile membership requires declared workspace sources without package locks, producers or tool bindings");
            }
            GraphGenerator.Run(new SyncOptions(
                Root: view.Root,
                Sdk: sdkDirectory.Path,
                Entries: projects,
                Check: parseResult.GetValue(checkOpt),
                OutputRoot: rootPath,
                Configuration: configuration,
                Framework: framework,
                View: view,
                PackageBuild: packageBuild,
                PackageInputs: packageInputs,
                Mappings: new GraphMappings(mappings),
                ResolveReferences: resolveReferences,
                PublicationRoot: preparation?.Output,
                SingleNode: singleNode,
                PartitionReport: partitionReport,
                DeclaredSources: preparation?.Sources,
                InferReferences: inferReferences,
                GroupPlan: groupPlan,
                CompileMembership: compileMembership,
                ContractOnly: contractOnly));
            return 0;
        });

        return await CliHost.RunAsync(root, args);
    }

    private static SdkDirectory ConfigureSdk(string sdkArgument)
    {
        var sdkDirectory = new SdkDirectory(OperatingSystem.IsWindows() ? sdkArgument : WorkspaceView.PhysicalPath(sdkArgument));
        var sdk = sdkDirectory.Path;
        MSBuildContext.Bind(sdk);
        MSBuildContext.ConfigureEnvironment(sdk, disableWorkloadResolver: true);
        return sdkDirectory;
    }

    private static string ValidateSimpleName(string option, string value)
    {
        if (!RelativePathComponents.IsSimpleAsciiName(value))
        {
            throw new ArgumentException(option + " requires a nonempty name using letters, digits, dots, underscores or hyphens");
        }
        return value;
    }
}
