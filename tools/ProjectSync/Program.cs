namespace RulesMSBuild.ProjectSync;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 0 && args[0] == "publish")
            {
                PreparedSync.Publish(args[1..]);
                return 0;
            }
            if (args.Length == 3 && args[0] is ("stage" or "stage-copy"))
            {
                PreparedSync.Stage(args[1], args[2], copyRunfiles: args[0] == "stage-copy");
                return 0;
            }
            if (args.Length != 0 && args[0] == "nuget-update")
            {
                NuGetUpdate.Run(args[1..]).GetAwaiter().GetResult();
                return 0;
            }
            using var preparation = args.Length > 0 && args[0] == "prepare" ? new PreparedWorkspace() : null;
            if (preparation is not null)
            {
                args = preparation.Configure(args[1..]);
            }
            var isolatedOutput = args.Length > 2 && args[0] == "windows-prepared" ? args[1] : null;
            var parentScratch = isolatedOutput is not null ? args[2] : null;
            if (isolatedOutput is not null)
            {
                args = args[3..];
            }
            if (args.Length < 3)
            {
                throw new ArgumentException("ProjectSync <workspace> <sdk-directory> <project.csproj|project.fsproj|project.ilproj|dirs.proj>... [--check] [--partition-report] [--configuration Release] [--framework TFM] [--package-build] [--resolve-references] [--package-input FILE] [--mappings mappings.json] [--qualification-cache DIR [--qualification-cache-url URL] [--qualification-cache-read-only]]");
            }
            using var profile = SyncProfile.Measure("sync-total");
            using var sdkDirectory = new SdkDirectory(OperatingSystem.IsWindows() ? args[1] : WorkspaceView.PhysicalPath(args[1]));
            var sdk = sdkDirectory.Path;
            System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) => File.Exists(Path.Combine(sdk, name.Name + ".dll")) ? context.LoadFromAssemblyPath(Path.Combine(sdk, name.Name + ".dll")) : null;
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(sdk))!, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
            Environment.SetEnvironmentVariable("MSBuildEnableWorkloadResolver", "false");
            Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(sdk, "MSBuild.dll"));
            Environment.SetEnvironmentVariable("MSBuildSDKsPath", Path.Combine(sdk, "Sdks"));
            var projects = new List<string>();
            string? mappings = null;
            var check = false;
            var partitionReport = false;
            var packageBuild = false;
            var resolveReferences = false;
            var inferReferences = false;
            var qualificationReadOnly = RulesMSBuild.ProjectCache.ProjectCachePolicy.ReadOnly(
                Environment.GetEnvironmentVariable("RULES_MSBUILD_PROJECT_CACHE_READ_ONLY"));
            Environment.SetEnvironmentVariable("RULES_MSBUILD_PROJECT_CACHE_READ_ONLY", null);
            string? qualificationDirectory = null;
            string? qualificationUrl = null;
            string? graphRunner = null;
            var packageInputs = new List<string>();
            var configuration = "Release";
            var framework = "";
            string? inputs = null;
            string? runfiles = null;
            for (var i = 2; i < args.Length; i++)
            {
                if (args[i] == "--check")
                {
                    check = true;
                }
                else if (args[i] == "--partition-report")
                {
                    partitionReport = true;
                }
                else if (args[i] == "--package-build")
                {
                    packageBuild = true;
                }
                else if (args[i] == "--infer-references")
                {
                    inferReferences = true;
                }
                else if (args[i] == "--resolve-references")
                {
                    resolveReferences = true;
                }
                else if (args[i] == "--qualification-cache-read-only")
                {
                    qualificationReadOnly = true;
                }
                else if (args[i] is "--qualification-cache" or "--qualification-cache-url" or "--seed-build-cache")
                {
                    var option = args[i];
                    if (++i == args.Length || args[i].Length == 0)
                    {
                        throw new ArgumentException(option + " requires a value");
                    }
                    if (option == "--qualification-cache")
                    {
                        qualificationDirectory = WorkspaceView.PhysicalPath(args[i]);
                    }
                    else if (option == "--seed-build-cache")
                    {
                        graphRunner = Path.GetDirectoryName(WorkspaceView.PhysicalPath(Path.Combine(args[i], "GraphBuild.dll")))!;
                    }
                    else
                    {
                        qualificationUrl = args[i];
                    }
                }
                else if (args[i] == "--package-input")
                {
                    if (++i == args.Length)
                    {
                        throw new ArgumentException("--package-input requires a workspace-relative file");
                    }
                    packageInputs.Add(WorkspaceView.Safe(args[i]));
                }
                else if (args[i] is "--configuration" or "--framework")
                {
                    var option = args[i];
                    if (++i == args.Length || args[i].Length == 0 || args[i].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '_' and not '-'))
                    {
                        throw new ArgumentException(option + " requires a nonempty name using letters, digits, dots, underscores or hyphens");
                    }
                    if (option == "--configuration")
                    {
                        configuration = args[i];
                    }
                    else
                    {
                        framework = args[i];
                    }
                }
                else if (args[i] is "--inputs" or "--runfiles")
                {
                    var option = args[i];
                    if (++i == args.Length)
                    {
                        throw new ArgumentException(option + " requires a path");
                    }
                    if (option == "--inputs")
                    {
                        inputs = Path.GetFullPath(args[i]);
                    }
                    else
                    {
                        runfiles = Path.GetFullPath(args[i]);
                    }
                }
                else if (args[i] == "--mappings")
                {
                    if (++i == args.Length)
                    {
                        throw new ArgumentException("--mappings requires a JSON file");
                    }
                    mappings = Path.GetFullPath(args[i], Path.GetFullPath(args[0]));
                }
                else if (args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    throw new ArgumentException("Unknown or incomplete option: " + args[i]);
                }
                else
                {
                    projects.Add(args[i]);
                }
            }
            if ((qualificationDirectory is not null && !resolveReferences) || (qualificationUrl is not null && qualificationDirectory is null))
            {
                throw new ArgumentException("Qualification caching requires --resolve-references and --qualification-cache");
            }
            if (graphRunner is not null && qualificationDirectory is null)
            {
                throw new ArgumentException("--seed-build-cache requires --qualification-cache");
            }
            var inside = QualificationSandbox.Inside;
            var bearerToken = Environment.GetEnvironmentVariable("RULES_MSBUILD_PROJECT_CACHE_BEARER_TOKEN");
            if (inside && graphRunner is not null)
            {
                foreach (var name in new[] { "RULES_MSBUILD_SYNC_SANDBOX", "RULES_MSBUILD_SYNC_SEED_RUNNER", "DOTNET_GENERATE_ASPNET_CERTIFICATE", "DOTNET_MULTILEVEL_LOOKUP", "MSBuildEnableWorkloadResolver", "RULES_MSBUILD_SYNC_PROFILE", "RULES_MSBUILD_PROJECT_CACHE_BEARER_TOKEN" })
                {
                    Environment.SetEnvironmentVariable(name, null);
                }
            }
            var root = WorkspaceView.PhysicalPath(args[0]);
            if (qualificationDirectory is not null && (QualificationInputs.Overlaps(root, qualificationDirectory) ||
                QualificationInputs.Overlaps(Path.GetDirectoryName(Path.GetDirectoryName(sdk))!, qualificationDirectory) || OperatingSystem.IsWindows()))
            {
                throw new ArgumentException("Qualification cache requires a separate directory on Linux");
            }
            if (qualificationDirectory is not null && !QualificationSandbox.Inside)
            {
                return QualificationSandbox.Run(root, sdk, projects.ToArray(), check, configuration, framework,
                    packageInputs.ToArray(), mappings, inputs, runfiles, new QualificationOptions(qualificationDirectory, qualificationUrl, graphRunner, bearerToken, qualificationReadOnly));
            }
            // Consume the runner setting before MSBuild imports environment variables as properties.
            var singleNode = isolatedOutput is not null || Environment.GetEnvironmentVariable("RULES_MSBUILD_GRAPH_SINGLE_NODE") == "1";
            Environment.SetEnvironmentVariable("RULES_MSBUILD_GRAPH_SINGLE_NODE", null);
            using var view = SyncProfile.Run("producer-bindings", () => WorkspaceView.Create(root, inputs, runfiles, parentScratch));
            if (graphRunner is not null)
            {
                Environment.SetEnvironmentVariable("NUGET_HTTP_CACHE_PATH", null);
            }
            if (view.HasIncompleteGraphBindings)
            {
                throw new InvalidDataException("Sync requires complete tool layouts in msbuild_sync bindings");
            }
            GraphGenerator.Run(view.Root, sdk, projects.ToArray(), check, root, configuration, framework, view, packageBuild, packageInputs.ToArray(), new GraphMappings(mappings), resolveReferences,
                qualificationDirectory is null ? null : new QualificationOptions(qualificationDirectory, qualificationUrl, graphRunner, bearerToken, qualificationReadOnly),
                QualificationSandbox.Inside ? QualificationSandbox.Base + "/output" : isolatedOutput ?? preparation?.Output, singleNode: singleNode, partitionReport: partitionReport, declaredSources: preparation?.Sources, inferReferences: inferReferences);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally
        {
            SyncFiles.Report();
        }
    }
}
