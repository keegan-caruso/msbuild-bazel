using System.CommandLine;

namespace RulesMSBuild.ProjectSync;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            Environment.SetEnvironmentVariable(CppHelperBinding.RestorePhase, null);
            return Execute(args, preparation: null);
        }
        finally
        {
            SyncFiles.Report();
        }
    }

    private static int Execute(string[] args, PreparedWorkspace? preparation)
    {
        // --init and --update follow "<workspace> <sdk> --init|--update ..." emitted by sync launchers.
        if (preparation is null && args.Length >= 3 && args[2] is "--init" or "--update")
        {
            try
            {
                return RunSpecialCommand(args);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        var root = CliHost.CreateRoot("Synchronize MSBuild projects into Bazel graph contracts and Starlark declarations.");

        if (preparation is null)
        {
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
            prepare.SetAction(parseResult =>
            {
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
                return Execute(configured, preparedWorkspace);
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
        projectsArg.Validators.Add(result =>
        {
            foreach (var token in result.Tokens)
            {
                if (token.Value.StartsWith("--", StringComparison.Ordinal))
                {
                    result.AddError("Unknown or incomplete option: " + token.Value);
                }
            }
        });
        var checkOpt = new Option<bool>("--check");
        var partitionReportOpt = new Option<bool>("--partition-report");
        var packageBuildOpt = new Option<bool>("--package-build");
        var inferReferencesOpt = new Option<bool>("--infer-references");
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

        root.Add(workspace);
        root.Add(sdkDirectoryArg);
        root.Add(projectsArg);
        root.Add(checkOpt);
        root.Add(partitionReportOpt);
        root.Add(packageBuildOpt);
        root.Add(inferReferencesOpt);
        root.Add(resolveReferencesOpt);
        root.Add(packageInputOpt);
        root.Add(configurationOpt);
        root.Add(frameworkOpt);
        root.Add(inputsOpt);
        root.Add(runfilesOpt);
        root.Add(mappingsOpt);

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

            using var profile = SyncProfile.Measure("sync-total");
            using var sdkDirectory = ConfigureSdk(sdkPath);
            var rootPath = WorkspaceView.PhysicalPath(workspacePath);
            // Consume the runner setting before MSBuild imports environment variables as properties.
            var singleNode = Environment.GetEnvironmentVariable("RULES_MSBUILD_GRAPH_SINGLE_NODE") == "1";
            Environment.SetEnvironmentVariable("RULES_MSBUILD_GRAPH_SINGLE_NODE", null);
            using var view = SyncProfile.Run("producer-bindings", () => WorkspaceView.Create(rootPath, inputs, runfiles));
            if (view.HasIncompleteGraphBindings)
            {
                throw new InvalidDataException("Sync requires complete tool layouts in msbuild_sync bindings");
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
                PackageBuild: parseResult.GetValue(packageBuildOpt),
                PackageInputs: packageInputs,
                Mappings: new GraphMappings(mappings),
                ResolveReferences: parseResult.GetValue(resolveReferencesOpt),
                PublicationRoot: preparation?.Output,
                SingleNode: singleNode,
                PartitionReport: parseResult.GetValue(partitionReportOpt),
                DeclaredSources: preparation?.Sources,
                InferReferences: parseResult.GetValue(inferReferencesOpt)));
            return 0;
        });

        return CliHost.Run(root, args);
    }

    private static int RunSpecialCommand(string[] args)
    {
        using var profile = SyncProfile.Measure("sync-total");
        using var sdkDirectory = ConfigureSdk(args[1]);
        var root = WorkspaceView.PhysicalPath(args[0]);
        if (args[2] == "--update")
        {
            if (args.Length < 5)
            {
                throw new ArgumentException("Expected update mode and action");
            }
            WorkspaceUpdate.Run(root, sdkDirectory.Path, args[3] == "packages", args[4] == "upgrade", args[5..]);
            return 0;
        }
        WorkspaceInit.Run(root, sdkDirectory.Path, args[3..]);
        return 0;
    }

    private static SdkDirectory ConfigureSdk(string sdkArgument)
    {
        var sdkDirectory = new SdkDirectory(OperatingSystem.IsWindows() ? sdkArgument : WorkspaceView.PhysicalPath(sdkArgument));
        var sdk = sdkDirectory.Path;
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) => File.Exists(Path.Combine(sdk, name.Name + ".dll")) ? context.LoadFromAssemblyPath(Path.Combine(sdk, name.Name + ".dll")) : null;
        Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(sdk))!, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        Environment.SetEnvironmentVariable("MSBuildEnableWorkloadResolver", "false");
        Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(sdk, "MSBuild.dll"));
        Environment.SetEnvironmentVariable("MSBuildSDKsPath", Path.Combine(sdk, "Sdks"));
        return sdkDirectory;
    }

    private static string ValidateSimpleName(string option, string value)
    {
        if (value.Length == 0 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '_' and not '-'))
        {
            throw new ArgumentException(option + " requires a nonempty name using letters, digits, dots, underscores or hyphens");
        }
        return value;
    }
}
