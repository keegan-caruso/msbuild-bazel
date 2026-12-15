using System.Text.Json;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;
using Microsoft.Build.ProjectCache;
using RulesMSBuild.ProjectCache;

namespace RulesMSBuild.GraphBuild;

internal static class GraphRunner
{
    internal static async Task<int> Run(string[] args, GraphRunOptions options, EvaluationSession? evaluation = null, string? sdkDigest = null, string[]? sandboxReferences = null)
    {
        if (args.Length < 4 || args[0] is not ("inspect" or "build" or "action" or "prepare" or "partition-restore"))
        {
            Console.Error.WriteLine("Usage: GraphBuild inspect ROOT CONTRACT REPORT | prepare ROOT CONTRACT REPORT OUTPUT | build/action ROOT CONTRACT REPORT CACHE [TARGET] [no-read]");
            return 2;
        }
        var bazelCacheOnly = sandboxReferences is not null && sdkDigest is null;
        if (bazelCacheOnly && (options.PartitionAssets is null || options.RemoteUrl is not null || options.LocalState is not null ||
            options.Prepared is not null || evaluation is not null || options.ReuseBuildCache || args[0] != "action" ||
            args.Length != 6 || args[5] != "Build"))
        {
            throw new InvalidDataException("Bazel-only caching requires a fresh direct partition Build with shared restore");
        }
        if (options.LocalState is not null && args[0] is not ("build" or "action"))
        {
            throw new InvalidDataException("Retained state supports build/action only");
        }
        if (options.ReadOnlyPackages && (options.Prepared is null || args[0] != "action"))
        {
            throw new InvalidDataException("Read-only packages require a prepared graph action");
        }
        GraphProfile.Reset(options.Profile, options.EvaluationProfile);
        var totalTimer = System.Diagnostics.Stopwatch.StartNew();
        var contract = JsonSerializer.Deserialize<GraphContract>(File.ReadAllText(args[2]))
            ?? throw new InvalidDataException("Missing graph contract");
        var declaredSdk = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? throw new InvalidDataException("DOTNET_ROOT is required");
        using var selectedSdk = new SdkDirectory(Path.Combine(declaredSdk, "sdk", contract.SdkVersion));
        MSBuildContext.Bind(selectedSdk.Path);
        return await RunBound(args, options, evaluation, sdkDigest, sandboxReferences, contract, selectedSdk.Path, totalTimer, bazelCacheOnly);
    }

    // The JIT can load MSBuild types before the first instruction in this method.
    private static async Task<int> RunBound(string[] args, GraphRunOptions options, EvaluationSession? evaluation,
        string? sdkDigest, string[]? sandboxReferences, GraphContract contract, string sdk, System.Diagnostics.Stopwatch totalTimer, bool bazelCacheOnly)
    {
        var remoteUrl = options.RemoteUrl;
        var bearerToken = options.BearerToken;
        var localStatePath = options.LocalState;
        var preparedPath = options.Prepared;
        var readOnlyPackages = options.ReadOnlyPackages;
        var profile = options.Profile;
        var allocatedBefore = profile ? GC.GetTotalAllocatedBytes(precise: true) : 0;
        var copyMode = options.CopyMode;
        var root = args[1];
        var report = Path.GetFullPath(args[3]);
        var cache = args.Length > 4 ? Path.GetFullPath(args[4]) : null;
        using var workspace = new ShortDirectory(root, workingDirectory: true);
        root = Directory.GetCurrentDirectory();
        var sdkRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
        var links = sandboxReferences is null ? null : SandboxBuild.Prepare(contract, root, sandboxReferences, options.PartitionAssets is not null);
        var sandboxInputCount = links?.Count;
        var contractFiles = new ContractFiles(root, sdkRoot, links);
        foreach (var (path, digest) in contract.DefinitionDigests ?? [])
        {
            var source = contractFiles.ResolveInput(path);
            if (!File.Exists(source) || ContractFiles.Digest(source) != digest)
            {
                throw new InvalidDataException("Graph definition changed; rerun sync: " + path);
            }
        }
        Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", Path.Combine(sdkRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(sdk, "MSBuild.dll"));
        Environment.SetEnvironmentVariable("MSBuildSDKsPath", Path.Combine(sdk, "Sdks"));
        // Resolve package SDKs and key preparation against the same owned package root.
        Environment.SetEnvironmentVariable("NUGET_PACKAGES", Path.Combine(root, ".nuget"));
        if (contract.EntryProperties?.Count > 0 && contract.Version is not (6 or 7 or 8 or 9 or 10 or 11 or 12 or 13))
        {
            throw new InvalidDataException("Entry properties require graph contract version 6, 7, 8, 9, 10, 11, 12 or 13");
        }
        RulesMSBuild.GraphEntryProperties.Validate(contract.Entries ?? [contract.Entry], contract.EntryProperties ?? [], (contract.ToolProperties ?? []).Keys);
        var target = args[0] is "build" or "action" && args.Length > 5 ? args[5] : "Build";
        contract = GraphTools.Bind(contract, root, sdkRoot);
        if (!options.ReuseBuildCache)
        {
            contract = contract.ForTarget(target);
        }
        using var localState = localStatePath is null ? null : new LocalGraphState(localStatePath, contract, contractFiles);
        GraphDirectories.Prepare(contract, contractFiles, create: args[0] is "action" or "prepare" or "partition-restore");
        if (args[0] == "partition-restore")
        {
            PartitionRestore.Create(contract, root, sdkRoot, cache ?? throw new InvalidDataException("Missing restore destination"), options.SingleNode);
            return 0;
        }
        if (args[0] == "prepare")
        {
            PreparedRestore.Create(contract, root, sdkRoot, cache ?? throw new InvalidDataException("Prepared output is required"), options.SingleNode);
            File.WriteAllText(report, JsonSerializer.Serialize(new
            {
                preparationSeconds = totalTimer.Elapsed.TotalSeconds
            }));
            return 0;
        }
        RestoredInputs? prepared = null;
        var restoreTimer = System.Diagnostics.Stopwatch.StartNew();
        if (args[0] == "action")
        {
            if (options.PartitionAssets is { } assets)
            {
                contract = PartitionReferences.Prepare(contract);
                if (contract.PackageDigests is { Length: > 0 })
                {
                    links ??= new(StringComparer.Ordinal);
                }
                contract = PartitionRestore.Apply(contract, root, sdkRoot, Path.GetFullPath(assets), links);
            }
            else if (preparedPath is null)
            {
                contract = Restore.Run(contract, root, sdkRoot, options.SingleNode);
            }
            else
            {
                prepared = PreparedRestore.Apply(contract, root, sdkRoot, preparedPath, readOnlyPackages);
                contract = prepared.Contract;
            }
        }
        restoreTimer.Stop();
        var designTime = target == "DesignTimeBuild";
        if (designTime)
        {
            if (localState is not null || evaluation is not null)
            {
                throw new InvalidDataException("DesignTimeBuild requires a fresh non-worker graph");
            }
            contract = DesignTimeBuild.Configure(contract);
        }
        // Replay omissions are validated against actual requested targets by
        // the plugin. Keep that path for contracts which opt into them.
        bazelCacheOnly &= !contract.Projects.Values.Any(project => project.ReplayOmissions is { Length: > 0 } ||
            project.Configurations?.Any(config => config.ReplayOmissions is { Length: > 0 }) == true);
        using var initialInputs = new GraphInputs(contract, root, sdkRoot, restored: args[0] == "action", prepared: prepared, evaluation: evaluation, immutableSdkDigest: sdkDigest, debugSourceRoot: options.DebugSourceRoot, links: links, bazelCacheOnly: bazelCacheOnly);
        var inputs = initialInputs;
        if (designTime)
        {
            return DesignTimeBuild.Run(inputs, root, report);
        }
        if (args[0] is "build" or "action")
        {
            TemporaryOutputs temporaryOutputs;
            using (GraphProfile.Measure("temporaryOutputValidation"))
            {
                temporaryOutputs = new TemporaryOutputs(contract, inputs);
            }
            if (target is not ("Build" or "Pack" or "Publish"))
            {
                throw new InvalidDataException("The graph runner currently qualifies Build, Pack and Publish; execute tests through Bazel test actions");
            }
            localState?.Prepare(inputs, target);
            foreach (var directory in inputs.Graph.ProjectNodes.SelectMany(inputs.OutputDirectories))
            {
                if (localState is null && Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    throw new InvalidDataException("Graph execution requires empty declared output directories: " + directory);
                }
            }
            foreach (var path in inputs.Graph.ProjectNodes.SelectMany(inputs.DeclaredOutputFiles))
            {
                if (localState is null && Path.Exists(path))
                {
                    throw new InvalidDataException("Graph execution requires absent declared output files: " + path);
                }
            }
            if (contract.ExternalProjects is { Count: > 0 } external)
            {
                if (target != "Build" || localState is not null || options.ReuseBuildCache)
                {
                    throw new InvalidDataException("External projects require an ordinary Build");
                }
                if (inputs.OwnedOnly)
                {
                    PartitionReferences.Stage(inputs, contract, external);
                }
                else
                {
                    ExternalProject.Stage(inputs, external);
                }
            }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var payloads = new SnapshotPayloads(cache ?? throw new InvalidDataException("Cache directory is required"));
            using var remote = remoteUrl is null ? null : new RemoteSnapshotStore(new Uri(remoteUrl.TrimEnd('/') + "/"), bearerToken: bearerToken, profile: profile, contentStore: payloads, readOnly: options.RemoteReadOnly);
            var materializer = new FileMaterializer(copyMode == "clone", profile);
            var plugin = new GraphCache(inputs, cache ?? throw new InvalidDataException("Cache directory is required"), args.Length < 7 || args[6] != "no-read", remote, materializer, payloads, temporaryOutputs, localState);
            var buildEvaluation = profile || evaluation is not null || contract.ExternalProjects is not null ? new BuildEvaluationCounter() : null;
            var parameters = new BuildParameters(inputs.Collection)
            {
                MaxNodeCount = options.SingleNode ? 1 : 4,
                EnableNodeReuse = false,
                DisableInProcNode = evaluation is not null,
                ProjectCacheDescriptor = bazelCacheOnly ? null : ProjectCacheDescriptor.FromInstance(plugin),
                Loggers = [new Microsoft.Build.Logging.ConsoleLogger(Microsoft.Build.Framework.LoggerVerbosity.Minimal)],
            };
            if (buildEvaluation is not null)
            {
                parameters.Loggers = parameters.Loggers.Append(buildEvaluation);
            }
            if (profile)
            {
                parameters.Loggers = parameters.Loggers.Append(new Microsoft.Build.Logging.BinaryLogger
                {
                    Parameters = Path.ChangeExtension(report, ".binlog") + ";ProjectImports=None"
                });
            }
            var buildSeedHits = 0;
            var buildSeedMisses = 0;
            if (options.ReuseBuildCache)
            {
                if (target is not ("Pack" or "Publish") || localState is not null || evaluation is not null)
                {
                    throw new InvalidDataException("Build cache handoff requires a fresh Pack or Publish action");
                }
                if (inputs.Graph.ProjectNodes.Any(node => inputs.For(node).ReplayOmissions is { Length: > 0 }))
                {
                    throw new InvalidDataException("Build cache handoff does not support replay omissions");
                }
                using var buildManager = new BuildManager();
                var build = buildManager.Build(parameters, new GraphBuildRequestData(inputs.Graph, ["Build"], null,
                    BuildRequestDataFlags.ProvideProjectStateAfterBuild));
                if (build.OverallResult != BuildResultCode.Success)
                {
                    Console.Error.WriteLine(build.Exception);
                    return 1;
                }
                inputs.VerifyUnchangedInputs();
                temporaryOutputs.Discard(build);
                await plugin.SaveAsync(build);
                buildSeedHits = plugin.Hits;
                buildSeedMisses = plugin.Misses;
            }
            using var targetInputs = options.ReuseBuildCache ? new GraphInputs(contract.ForTarget(target) with
            {
                Properties = new Dictionary<string, string>(contract.Properties, StringComparer.OrdinalIgnoreCase) { ["NoBuild"] = "true" }
            }, root, sdkRoot, restored: true, prepared: prepared, immutableSdkDigest: inputs.SdkDigest, debugSourceRoot: options.DebugSourceRoot) : null;
            if (targetInputs is not null)
            {
                var expected = inputs.Graph.ProjectNodes.SelectMany(inputs.OutputDirectories).ToHashSet(StringComparer.Ordinal);
                if (target == "Publish")
                {
                    expected.UnionWith(inputs.PublishDirectories);
                }
                if (!expected.SetEquals(targetInputs.Graph.ProjectNodes.SelectMany(targetInputs.OutputDirectories)))
                {
                    throw new InvalidDataException("Build cache handoff changes declared output directories with NoBuild=true");
                }
                RequireHandoffOutputs(inputs, targetInputs);
                inputs = targetInputs;
                temporaryOutputs = new TemporaryOutputs(contract, inputs);
                // Build snapshots do not qualify Pack/Publish products or hooks.
                // Cache the complete two-phase action through Bazel instead.
                parameters.ProjectCacheDescriptor = null;
            }
            using var manager = new BuildManager();
            var flags = !options.ReuseBuildCache && inputs.Graph.ProjectNodes.Any(node => inputs.For(node).CompilerReferencesComplete)
                ? BuildRequestDataFlags.ProvideProjectStateAfterBuild : BuildRequestDataFlags.None;
            var result = manager.Build(parameters, new GraphBuildRequestData(inputs.Graph, [target], null, flags));
            if (result.OverallResult != BuildResultCode.Success)
            {
                Console.Error.WriteLine(result.Exception);
                foreach (var pair in result.ResultsByNode)
                {
                    Console.Error.WriteLine(pair.Key.ProjectInstance.FullPath + ": " + pair.Value.Exception);
                }
                return 1;
            }
            if (evaluation is not null && buildEvaluation!.Evaluations != 0)
            {
                throw new InvalidDataException("Retained graph build nodes unexpectedly reevaluated");
            }
            if (contract.ExternalProjects is { Count: > 0 } producers)
            {
                foreach (var path in producers.Keys)
                {
                    if (buildEvaluation!.CompilerProjects.ContainsKey(inputs.Files.ResolveInput(path)))
                    {
                        throw new InvalidDataException("External project unexpectedly compiled: " + path);
                    }
                }
            }
            var executionSeconds = timer.Elapsed.TotalSeconds;
            var verificationTimer = System.Diagnostics.Stopwatch.StartNew();
            inputs.VerifyUnchangedInputs();
            var temporaryDirectoriesRemoved = temporaryOutputs.Discard(result);
            inputs.VerifyPackagingOutputs(target);
            if (bazelCacheOnly)
            {
                plugin.VerifyFreshBuild(result);
            }
            verificationTimer.Stop();
            var snapshotTimer = System.Diagnostics.Stopwatch.StartNew();
            if (!options.ReuseBuildCache && !bazelCacheOnly)
            {
                await plugin.SaveAsync(result);
                plugin.DiscardReplayOmissions();
            }
            snapshotTimer.Stop();
            localState?.Complete();
            File.WriteAllText(report, JsonSerializer.Serialize(new
            {
                intermediates = GraphPublication.Intermediates(inputs, target),
                externalProjects = contract.ExternalProjects?.Keys,
                evaluatedProjects = inputs.Graph.ProjectNodes.Count,
                ownedOnly = inputs.OwnedOnly,
                materialization = materializer.Report,
                sandboxInputCount,
                operations = GraphProfile.Report,
                evaluationProfile = inputs.EvaluationProfile,
                evaluationState = evaluation?.Report,
                remote = remote?.Report,
                restoreSeconds = restoreTimer.Elapsed.TotalSeconds,
                preparedRestore = prepared is not null,
                partitionRestore = options.PartitionAssets is not null && contract.PackageDigests is not { Length: > 0 },
                cachedPackageRestore = options.PartitionAssets is not null && contract.PackageDigests is { Length: > 0 },
                readOnlyPreparedPackages = prepared?.ReadOnlyPackages == true,
                retainedState = localState?.Reusable ?? false,
                executionSeconds,
                verificationSeconds = verificationTimer.Elapsed.TotalSeconds,
                temporaryDirectoriesRemoved,
                bazelCacheOnly,
                snapshotSeconds = bazelCacheOnly ? 0 : snapshotTimer.Elapsed.TotalSeconds,
                buildSeedHits,
                buildSeedMisses,
                hits = options.ReuseBuildCache ? 0 : plugin.Hits,
                misses = options.ReuseBuildCache ? 0 : plugin.Misses,
                buildAndSnapshotSeconds = timer.Elapsed.TotalSeconds,
                evaluationSeconds = inputs.EvaluationSeconds + (targetInputs is null ? 0 : initialInputs.EvaluationSeconds),
                buildNodeEvaluations = buildEvaluation?.Evaluations,
                compilerTasks = buildEvaluation?.CompilerTasks,
                compilerSeconds = profile ? buildEvaluation?.CompilerSeconds : null,
                runnerAllocatedBytes = profile ? GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore : (long?)null,
                compilerProjects = buildEvaluation?.CompilerProjects,
                inputHashSeconds = inputs.InputHashSeconds + (targetInputs is null ? 0 : initialInputs.InputHashSeconds),
                totalSeconds = totalTimer.Elapsed.TotalSeconds
            }));
            return 0;
        }
        File.WriteAllText(report, JsonSerializer.Serialize(inputs.Graph.ProjectNodes.Select(node => new
        {
            project = inputs.Relative(node),
            properties = node.ProjectInstance.GlobalProperties,
            fingerprint = inputs.Fingerprint(node),
        }), new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
    private static void RequireHandoffOutputs(GraphInputs build, GraphInputs target)
    {
        string Key(ProjectGraphNode node) => ConfiguredProjectKey.Create(node.ProjectInstance.FullPath,
            node.ProjectInstance.GlobalProperties.Where(pair => !pair.Key.Equals("NoBuild", StringComparison.OrdinalIgnoreCase)));
        var nodes = target.Graph.ProjectNodes.ToDictionary(Key, StringComparer.Ordinal);
        if (!nodes.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(build.Graph.ProjectNodes.Select(Key)))
        {
            throw new InvalidDataException("Build cache handoff changes configured projects with NoBuild=true");
        }
        foreach (var node in build.Graph.ProjectNodes)
        {
            var other = nodes[Key(node)];
            if (!other.ProjectInstance.GetPropertyValue("NoBuild").Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Build cache handoff requires effective NoBuild=true: " + other.ProjectInstance.FullPath);
            }
            foreach (var property in new[] { "TargetPath", "TargetRefPath", "OutputPath", "IntermediateOutputPath", "PublishDir", "PackageOutputPath" })
            {
                string PathValue(ProjectGraphNode project)
                {
                    var value = project.ProjectInstance.GetPropertyValue(property);
                    return value.Length == 0 ? "" : Path.TrimEndingDirectorySeparator(Path.GetFullPath(value.Replace('\\', '/'), Path.GetDirectoryName(project.ProjectInstance.FullPath)!));
                }
                if (PathValue(node) != PathValue(other))
                {
                    throw new InvalidDataException("Build cache handoff changes " + property + " with NoBuild=true: " + node.ProjectInstance.FullPath);
                }
            }
            if (!node.ProjectReferences.Select(Key).ToHashSet(StringComparer.Ordinal).SetEquals(other.ProjectReferences.Select(Key)))
            {
                throw new InvalidDataException("Build cache handoff changes project references with NoBuild=true");
            }
        }
    }

}
