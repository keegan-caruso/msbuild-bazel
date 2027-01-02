using System.CommandLine;

namespace RulesMSBuild.ProjectSync;

internal static class Program
{
    public static Task<int> Main(string[] args)
    {
        Environment.SetEnvironmentVariable(CppHelperBinding.RestorePhase, null);
        return Execute(args, preparation: null);
    }

    private static async Task<int> Execute(string[] args, PreparedWorkspace? preparation)
    {
        var root = CliHost.CreateRoot("Synchronize MSBuild projects into Bazel graph contracts and Starlark declarations.");

        if (preparation is null)
        {
            var evaluate = CliHost.CreateCommand("evaluate-contract", "Evaluate a locked workspace without publishing Starlark.");
            var sdkArgument = new Argument<string>("sdk-directory");
            var requestFile = new Argument<string>("request");
            var result = new Argument<string>("result");
            var qualify = new Option<bool>("--qualify") { Description = "Require caller approval on stdin before compiler qualification." };
            evaluate.Add(sdkArgument);
            evaluate.Add(requestFile);
            evaluate.Add(result);
            evaluate.Add(qualify);
            evaluate.SetAction(parseResult =>
            {
                using var sdk = ConfigureSdk(parseResult.GetRequiredValue(sdkArgument));
                ContractEvaluation.Run(sdk.Path, parseResult.GetRequiredValue(requestFile),
                    parseResult.GetRequiredValue(result), parseResult.GetValue(qualify));
                return 0;
            });
            root.Add(evaluate);

            var init = CliHost.CreateCommand("init", "Initialize a Bazel MSBuild workspace.", passthrough: true);
            var initWorkspace = new Argument<string>("workspace");
            var initSdk = new Argument<string>("sdk-directory");
            init.Add(initWorkspace);
            init.Add(initSdk);
            init.SetAction(async (parseResult, _) =>
            {
                using var sdkDirectory = ConfigureSdk(parseResult.GetRequiredValue(initSdk));
                await WorkspaceInit.Run(
                    WorkspaceView.PhysicalPath(parseResult.GetRequiredValue(initWorkspace)),
                    sdkDirectory.Path,
                    parseResult.UnmatchedTokens.ToArray());
                return 0;
            });
            root.Add(init);

            var inspect = CliHost.CreateCommand("inspect", "Evaluate workspace projects without restoring or building.");
            var inspectWorkspace = new Argument<string>("workspace");
            var inspectSdk = new Argument<string>("sdk-directory");
            var output = new Option<string>("--output") { Required = true };
            var excludes = new Option<string[]>("--exclude");
            var archives = new Option<string[]>("--sdk-archive");
            var configuration = new Option<string>("--configuration") { DefaultValueFactory = _ => "Release" };
            inspect.Add(inspectWorkspace);
            inspect.Add(inspectSdk);
            inspect.Add(output);
            inspect.Add(excludes);
            inspect.Add(archives);
            inspect.Add(configuration);
            inspect.SetAction(parseResult =>
            {
                Console.SetOut(Console.Error);
                using var sdk = ConfigureSdk(parseResult.GetRequiredValue(inspectSdk));
                WorkspaceInspection.Run(WorkspaceView.PhysicalPath(parseResult.GetRequiredValue(inspectWorkspace)),
                    sdk.Path, parseResult.GetRequiredValue(output), parseResult.GetValue(excludes) ?? [],
                    parseResult.GetValue(archives) ?? [], ValidateSimpleName("--configuration", parseResult.GetRequiredValue(configuration)));
                return 0;
            });
            root.Add(inspect);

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
            var sdkArg = new Argument<string>("sdk");
            var inputs = new Option<string>("--inputs") { Required = true };
            var stage = new Option<string?>("--stage");
            var mappings = new Option<string?>("--mappings");
            prepare.Add(sourcesArg);
            prepare.Add(outputArg);
            prepare.Add(sdkArg);
            prepare.Add(inputs);
            prepare.Add(stage);
            prepare.Add(mappings);
            prepare.SetAction(async (parseResult, _) =>
            {
                using var preparedWorkspace = new PreparedWorkspace();
                var request = new PreparedSyncInputs(
                    Sources: parseResult.GetRequiredValue(sourcesArg),
                    Output: parseResult.GetRequiredValue(outputArg),
                    SdkDirectory: parseResult.GetRequiredValue(sdkArg),
                    Inputs: parseResult.GetRequiredValue(inputs),
                    Stage: parseResult.GetValue(stage),
                    Mappings: parseResult.GetValue(mappings));
                return await Execute(preparedWorkspace.Configure(request, parseResult.UnmatchedTokens), preparedWorkspace);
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
        var refreshOpt = new Option<bool>("--refresh-workspace") { Hidden = true };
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
        root.Add(refreshOpt);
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
                projects.Any(project => !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))))
            {
                throw new InvalidDataException("Compile membership requires prepared package-free Sync without mappings");
            }
            if (inferReferences && (preparation is null || !packageBuild || !resolveReferences || packageInputs.Length != 0 || OperatingSystem.IsWindows()))
            {
                throw new InvalidDataException("Reference inference requires prepared POSIX Sync with --package-build, --resolve-references and no custom package inputs");
            }
            preparation?.ProjectSources(rootPath, packageBuild, inferReferences || compileMembership);
            var groupPlan = parseResult.GetValue(groupPlanOpt) is { } groupPlanFile
                ? ProjectGroupPlan.Read(groupPlanFile, projects, preparation ??
                    throw new InvalidDataException("Project groups require prepared Sync"))
                : null;
            var staging = !packageBuild ? WorkspaceStagingMode.Evaluation :
                preparation is null ? WorkspaceStagingMode.PackageCopy : WorkspaceStagingMode.PreparedPackage;
            using var view = WorkspaceView.Create(rootPath, inputs, runfiles, staging);
            if (view.HasIncompleteGraphBindings)
            {
                throw new InvalidDataException("Sync requires complete tool layouts in msbuild_sync bindings");
            }
            if (inferReferences && view.DefaultPackageLock is null)
            {
                throw new InvalidDataException("Reference inference requires a default package lock");
            }
            if (compileMembership && (view.DefaultPackageLock is not null || view.Labels.Count != 0 || view.GraphBindingLabels.Count != 0))
            {
                throw new InvalidDataException("Compile membership requires declared workspace sources without package locks, producers or tool bindings");
            }
            var refresh = parseResult.GetValue(refreshOpt);
            if (refresh && (preparation is not null || parseResult.GetValue(checkOpt)))
            {
                throw new InvalidDataException("Workspace refresh requires a writable workspace Sync");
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
                ContractOnly: contractOnly), refresh ? graph => WorkspaceInit.RefreshGraph(rootPath, graph) : null);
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
