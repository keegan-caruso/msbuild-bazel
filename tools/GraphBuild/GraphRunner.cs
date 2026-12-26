using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

internal static class GraphRunner
{
    internal static int Run(string[] args, GraphRunOptions options, SandboxInputs? sandboxReferences = null) =>
        Run(args, options, out _, sandboxReferences);

    internal static int Run(string[] args, GraphRunOptions options, out PublishedGraphState? published, SandboxInputs? sandboxReferences = null)
    {
        published = null;
        if (args.Length < 4 || args[0] is not ("inspect" or "build" or "action" or "prepare" or "partition-restore"))
        {
            Console.Error.WriteLine("Usage: GraphBuild inspect ROOT CONTRACT REPORT | prepare ROOT CONTRACT REPORT OUTPUT | build/action ROOT CONTRACT REPORT [TARGET]");
            return 2;
        }
        if (args[0] == "inspect" && args.Length != 4 ||
            args[0] is "prepare" or "partition-restore" && args.Length != 5 ||
            args[0] == "build" && args.Length > 5 ||
            args[0] == "action" && args.Length > 5 && (args.Length is not (8 or 9) || args[5] != "--publish"))
        {
            throw new InvalidDataException("Unexpected graph runner arguments");
        }
        if (options.ReadOnlyPackages && (options.Prepared is null || args[0] != "action"))
        {
            throw new InvalidDataException("Read-only packages require a prepared graph action");
        }
        GraphProfile.Reset(options.Profile);
        var totalTimer = System.Diagnostics.Stopwatch.StartNew();
        var rawContract = JsonSerializer.Deserialize<GraphContract>(File.ReadAllText(args[2]))
            ?? throw new InvalidDataException("Missing graph contract");
        var declaredSdk = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? throw new InvalidDataException("DOTNET_ROOT is required");
        using var selectedSdk = new SdkDirectory(Path.Combine(declaredSdk, "sdk", rawContract.SdkVersion));
        MSBuildContext.Bind(selectedSdk.Path);
        return RunBound(args, options, sandboxReferences, rawContract, selectedSdk.Path, totalTimer, out published);
    }

    // The JIT can load MSBuild types before the first instruction in this method.
    private static int RunBound(string[] args, GraphRunOptions options,
        SandboxInputs? sandboxReferences, GraphContract rawContract, string sdk, System.Diagnostics.Stopwatch totalTimer,
        out PublishedGraphState? published)
    {
        published = null;
        var contract = rawContract;
        var preparedPath = options.Prepared;
        var readOnlyPackages = options.ReadOnlyPackages;
        var profile = options.Profile;
        var allocatedBefore = profile ? GC.GetTotalAllocatedBytes(precise: true) : 0;
        var root = args[1];
        var report = Path.GetFullPath(args[3]);
        var destination = args[0] is "prepare" or "partition-restore" && args.Length > 4 ? Path.GetFullPath(args[4]) : null;
        using var workspace = new ShortDirectory(root, workingDirectory: true);
        root = Directory.GetCurrentDirectory();
        var sdkRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
        var links = sandboxReferences is null ? null : SandboxBuild.Prepare(contract, root, sandboxReferences, options.PartitionAssets is not null);
        var sandboxInputCount = links?.Count - sandboxReferences?.References.Count;
        var contractFiles = new ContractFiles(root, sdkRoot, links);
        var verifiedDigests = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, digest) in contract.DefinitionDigests ?? [])
        {
            var source = contractFiles.ResolveInput(path);
            if (!File.Exists(source) || ContractFiles.Digest(source) != digest)
            {
                throw new InvalidDataException("Graph definition changed; rerun sync: " + path + ". Run your sync target (bazel run //:sync).");
            }
            verifiedDigests[path] = ContractFiles.InputDigest(source, digest);
        }
        MSBuildContext.ConfigureEnvironment(sdk);
        // Resolve package SDKs and key preparation against the same owned package root.
        Environment.SetEnvironmentVariable("NUGET_PACKAGES", Path.Combine(root, ".nuget"));
        if (contract.EntryProperties?.Count > 0)
        {
            contract.RequireVersion(6, "Entry properties");
        }
        RulesMSBuild.GraphEntryProperties.Validate(contract.Entries ?? [contract.Entry], contract.EntryProperties ?? [], (contract.ToolProperties ?? []).Keys);
        var target = args[0] is "build" or "action" && args.Length > 4 ? args[4] : "Build";
        CppCliRestore.ValidateMode(contract, args[0], target, options);
        // Restore keys the full synchronized contract before target-specific
        // output selection. Check directory overlaps against the requested target.
        var restoreContract = GraphTools.Bind(contract, root, sdkRoot);
        contract = restoreContract.ForTarget(target);
        var engine = GraphBuildEngine.Select(contract);
        GraphDirectories.Prepare(contract, contractFiles, create: args[0] is "action" or "prepare" or "partition-restore");
        if (args[0] == "partition-restore")
        {
            PartitionRestore.Create(contract, root, sdkRoot, destination ?? throw new InvalidDataException("Missing restore destination"), options.SingleNode);
            return 0;
        }
        if (args[0] == "prepare")
        {
            PreparedRestore.Create(contract, root, sdkRoot, destination ?? throw new InvalidDataException("Prepared output is required"), options.SingleNode, verifiedDigests);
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
                contract = Restore.Run(contract, root, sdkRoot, options.SingleNode || engine.ForceSingleNodeRestore, verifiedDigests: verifiedDigests);
                // Stable locked partitions restore the complete reachable closure,
                // then compile only the projects owned by this Bazel action.
                if (contract.PackageDigests is { Length: > 0 } && contract.PartitionReferences is not null)
                {
                    contract = PartitionReferences.Prepare(contract);
                }
            }
            else
            {
                prepared = PreparedRestore.Apply(restoreContract, root, sdkRoot, preparedPath, readOnlyPackages, verifiedDigests);
                contract = prepared.Contract.ForTarget(target);
            }
        }
        restoreTimer.Stop();
        var designTime = target == "DesignTimeBuild";
        if (designTime)
        {
            contract = DesignTimeBuild.Configure(contract);
        }
        using var inputs = new GraphInputs(
            contract,
            root,
            sdkRoot,
            restored: args[0] == "action",
            prepared: prepared,
            debugSourceRoot: options.DebugSourceRoot,
            links: links,
            verifiedDigests: verifiedDigests,
            captureInputDigests: args[0] != "inspect");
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
            foreach (var directory in inputs.Graph.ProjectNodes.SelectMany(inputs.OutputDirectories))
            {
                if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any() &&
                    !CppCliRestore.ContainsOnlyHelperOutputs(contract, contractFiles, directory))
                {
                    throw new InvalidDataException("Graph execution requires empty declared output directories: " + directory);
                }
            }
            foreach (var path in inputs.Graph.ProjectNodes.SelectMany(inputs.DeclaredOutputFiles))
            {
                if (Path.Exists(path))
                {
                    throw new InvalidDataException("Graph execution requires absent declared output files: " + path);
                }
            }
            if (contract.ExternalProjects is { Count: > 0 } external)
            {
                if (target != "Build")
                {
                    throw new InvalidDataException("External projects require an ordinary Build");
                }
                if (inputs.OwnedOnly)
                {
                    PartitionReferences.Stage(inputs, contract, external);
                }
                else
                {
                    ExternalProjects.Stage(inputs, external);
                }
            }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var outcome = engine.Execute(contract, inputs, target, report, options);
            if (!outcome.Succeeded)
            {
                return 1;
            }
            var executionSeconds = timer.Elapsed.TotalSeconds;
            var verificationTimer = System.Diagnostics.Stopwatch.StartNew();
            inputs.VerifyUnchangedInputs();
            CppCliRestore.Verify(contract, contractFiles);
            var temporaryDirectoriesRemoved = outcome.DiscardTemporaryOutputs(temporaryOutputs);
            inputs.VerifyPackagingOutputs(target);
            var verification = new GraphVerification(inputs, temporaryOutputs);
            outcome.Verify(verification, inputs);
            verificationTimer.Stop();
            var buildEvaluation = outcome.Evaluation;
            var intermediates = GraphPublication.Intermediates(inputs, target).ToArray();
            published = new PublishedGraphState(rawContract, intermediates, verification.VerifiedRelativeDigests);
            File.WriteAllText(report, JsonSerializer.Serialize(new
            {
                intermediates,
                externalProjects = contract.ExternalProjects?.Keys,
                evaluatedProjects = inputs.Graph.ProjectNodes.Count,
                ownedOnly = inputs.OwnedOnly,
                sandboxInputCount,
                directReferenceCount = sandboxReferences?.References.Count,
                operations = GraphProfile.Report,
                restoreSeconds = restoreTimer.Elapsed.TotalSeconds,
                preparedRestore = prepared is not null,
                partitionRestore = options.PartitionAssets is not null && contract.PackageDigests is not { Length: > 0 },
                cachedPackageRestore = options.PartitionAssets is not null && contract.PackageDigests is { Length: > 0 },
                readOnlyPreparedPackages = prepared?.ReadOnlyPackages == true,
                executionSeconds,
                verificationSeconds = verificationTimer.Elapsed.TotalSeconds,
                temporaryDirectoriesRemoved,
                evaluationSeconds = inputs.EvaluationSeconds,
                buildNodeEvaluations = buildEvaluation?.Evaluations,
                compilerTasks = buildEvaluation?.CompilerTasks,
                compilerSeconds = profile ? buildEvaluation?.CompilerSeconds : null,
                runnerAllocatedBytes = profile ? GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore : (long?)null,
                compilerProjects = buildEvaluation?.CompilerProjects,
                inputHashSeconds = inputs.InputHashSeconds,
                totalSeconds = totalTimer.Elapsed.TotalSeconds
            }));
            return 0;
        }
        File.WriteAllText(report, JsonSerializer.Serialize(inputs.Graph.ProjectNodes.Select(node => new
        {
            project = inputs.Relative(node),
            properties = node.ProjectInstance.GlobalProperties,
        }), new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
}
