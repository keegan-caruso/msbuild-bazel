using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

internal sealed record GraphRunRequest(string Mode, string Root, string Contract, string Report, string Target = "Build", string? Output = null);

internal static class GraphRunner
{
    internal static int Run(GraphRunRequest request, GraphRunOptions options, out PublishedGraphState? published, SandboxInputs? sandboxReferences = null)
    {
        published = null;
        var rawContract = JsonSerializer.Deserialize<GraphContract>(File.ReadAllText(request.Contract))
            ?? throw new InvalidDataException("Missing graph contract");
        rawContract = options.ApplyArguments(rawContract);
        if (options.ManagedSdk && (rawContract.NativeAot ||
            rawContract.Properties.Any(pair => pair.Key.Equals("PublishAot", StringComparison.OrdinalIgnoreCase) && pair.Value.Equals("true", StringComparison.OrdinalIgnoreCase)) ||
            rawContract.Projects.Keys.Any(path => !path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith(".proj", StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidDataException("managed_sdk requires C# projects without NativeAOT. Set managed_sdk = False for a full SDK.");
        }
        var declaredSdk = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? throw new InvalidDataException("DOTNET_ROOT is required");
        using var selectedSdk = new SdkDirectory(Path.Combine(declaredSdk, "sdk", rawContract.SdkVersion));
        MSBuildContext.Bind(selectedSdk.Path);
        return RunBound(request, options, sandboxReferences, rawContract, selectedSdk.Path, out published);
    }

    private sealed record BuildExecutionOutcome(
        int TemporaryDirectoriesRemoved,
        MSBuildEvaluationCounter? Evaluation,
        IReadOnlyDictionary<string, string> VerifiedRelativeDigests);

    // The JIT can load MSBuild types before the first instruction in this method.
    private static int RunBound(GraphRunRequest request, GraphRunOptions options,
        SandboxInputs? sandboxReferences, GraphContract rawContract, string sdk,
        out PublishedGraphState? published)
    {
        published = null;
        var contract = rawContract;
        var root = request.Root;
        var report = Path.GetFullPath(request.Report);
        var destination = request.Output is null ? null : Path.GetFullPath(request.Output);
        var assets = options.PartitionAssets is null ? null : Path.GetFullPath(options.PartitionAssets);
        using var workspace = new ShortDirectory(root, workingDirectory: true);
        root = Directory.GetCurrentDirectory();
        var fallbackDigests = assets is not null
            ? PartitionRestore.StageGroupFallback(contract, assets, root)
            : null;
        if (fallbackDigests is not null)
        {
            options = options with
            {
                PartitionAssets = null
            };
        }
        var sdkRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
        var links = sandboxReferences is null ? null : SandboxBuild.Prepare(contract, root, sandboxReferences, options.PartitionAssets is not null);
        var sandboxInputCount = links?.Count - sandboxReferences?.Links.References.Count;
        var contractFiles = new ContractFiles(root, sdkRoot, links);
        var verifiedDigests = VerifyDefinitionDigests(contract, contractFiles);
        MSBuildContext.ConfigureEnvironment(sdk);
        // Resolve package SDKs and key preparation against the same owned package root.
        Environment.SetEnvironmentVariable("NUGET_PACKAGES", Path.Combine(root, ".nuget"));
        if (contract.EntryProperties?.Count > 0)
        {
            contract.RequireVersion(6, "Entry properties");
        }
        RulesMSBuild.GraphEntryProperties.Validate(contract.Entries ?? [contract.Entry], contract.EntryProperties ?? [], (contract.ToolProperties ?? []).Keys);
        var target = request.Target;
        CppCliRestore.ValidateMode(contract, request.Mode, target, options);
        // Restore keys the full synchronized contract before target-specific
        // output selection. Check directory overlaps against the requested target.
        var restoreContract = GraphTools.Bind(contract, root, sdkRoot);
        contract = restoreContract.ForTarget(target);
        var engine = GraphBuildEngine.Select(contract);
        GraphDirectories.Prepare(contract, contractFiles, create: request.Mode is "action" or "prepare" or "partition-restore");
        if (request.Mode == "partition-restore")
        {
            PartitionRestore.Create(contract, root, sdkRoot, destination ?? throw new InvalidDataException("Missing restore destination"), options.SingleNode, options.ScopedRestore, options.RequirePortableRestore);
            return 0;
        }
        if (request.Mode == "prepare")
        {
            PreparedRestore.Create(contract, root, sdkRoot, destination ?? throw new InvalidDataException("Prepared output is required"), options.SingleNode, verifiedDigests, options.TrustedSdk);
            File.WriteAllText(report, "{}");
            return 0;
        }
        RestoredInputs? prepared;
        (contract, prepared) = PrepareRestore(
            request, options, restoreContract, contract, engine, root, sdkRoot, ref links, verifiedDigests, fallbackDigests);
        var designTime = target == "DesignTimeBuild";
        if (designTime)
        {
            contract = DesignTimeBuild.Configure(contract);
        }
        if (target == "Pack")
        {
            // Let NuGet stamp both the package and its symbols at ZIP's epoch
            // before any signing steps. Never rewrite an existing archive.
            contract = contract with
            {
                Properties = new(contract.Properties, StringComparer.OrdinalIgnoreCase)
                {
                    ["DeterministicTimestamp"] = "1980-01-01T00:00:00Z"
                }
            };
            // Pack re-evaluates inner projects while collecting SDK output
            // groups. Their references have already been built by Bazel.
            if (contract.ExternalProjects is { Count: > 0 })
            {
                contract.Properties["BuildProjectReferences"] = "false";
            }
        }
        using var inputs = new GraphInputs(
            contract, new GraphEvaluationOptions(
            root,
            sdkRoot,
            Restored: request.Mode == "action",
            Prepared: prepared,
            DebugSourceRoot: options.DebugSourceRoot,
            Links: links,
            VerifiedDigests: verifiedDigests,
            CaptureInputDigests: request.Mode != "inspect"));
        if (options.ManagedSdk && inputs.Graph.ProjectNodes.Any(node =>
            node.ProjectInstance.GetPropertyValue("PublishAot").Equals("true", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("NativeAOT requires the full SDK. Set managed_sdk = False.");
        }
        if (designTime)
        {
            return DesignTimeBuild.Run(inputs, root, report);
        }
        if (request.Mode is "build" or "action")
        {
            var execution = ExecuteAndVerify(contract, inputs, contractFiles, engine, target, report, options);
            if (execution is null)
            {
                return 1;
            }
            published = WriteReportAndPublish(
                rawContract, contract, inputs, target, report, options, sandboxInputCount,
                sandboxReferences, prepared, execution);
            return 0;
        }
        File.WriteAllText(report, JsonSerializer.Serialize(inputs.Graph.ProjectNodes.Select(node => new
        {
            project = inputs.Relative(node),
            properties = node.ProjectInstance.GlobalProperties,
        }), new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static Dictionary<string, string> VerifyDefinitionDigests(GraphContract contract, ContractFiles contractFiles)
    {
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
        return verifiedDigests;
    }

    private static (GraphContract Contract, RestoredInputs? Prepared) PrepareRestore(
        GraphRunRequest request,
        GraphRunOptions options,
        GraphContract restoreContract,
        GraphContract contract,
        IGraphBuildEngine engine,
        string root,
        string sdkRoot,
        ref InputLinks? links,
        Dictionary<string, string> verifiedDigests,
        IReadOnlyDictionary<string, string>? fallbackDigests)
    {
        RestoredInputs? prepared = null;
        if (request.Mode == "action")
        {
            if (options.PartitionAssets is { } assets)
            {
                contract = PartitionReferences.Prepare(contract);
                if (contract.PackageDigests is { Length: > 0 })
                {
                    links ??= new();
                }
                contract = PartitionRestore.Apply(contract, root, sdkRoot, Path.GetFullPath(assets), links);
            }
            else if (options.Prepared is null)
            {
                contract = Restore.Run(contract, root, sdkRoot, options.SingleNode || engine.ForceSingleNodeRestore,
                    packageContentDigests: fallbackDigests, verifiedDigests: verifiedDigests);
                // Qualified partitions restore the complete reachable closure,
                // then compile only the projects owned by this Bazel action.
                if (contract.GroupReferenceOnly || contract.PackageDigests is { Length: > 0 } && contract.PartitionReferences is not null)
                {
                    contract = PartitionReferences.Prepare(contract);
                }
            }
            else
            {
                // Bazel may populate sandbox tree inputs with one symlink per leaf.
                // Resolve the declared manifest once, then validate its physical tree.
                var manifest = ShortDirectory.PhysicalPath(Path.Combine(options.Prepared, "manifest.json"));
                prepared = PreparedRestore.Apply(restoreContract, root, sdkRoot, Path.GetDirectoryName(manifest)!, links ??= new(), verifiedDigests, options.TrustedSdk);
                contract = prepared.Contract.ForTarget(request.Target);
            }
        }
        return (contract, prepared);
    }

    private static BuildExecutionOutcome? ExecuteAndVerify(
        GraphContract contract,
        GraphInputs inputs,
        ContractFiles contractFiles,
        IGraphBuildEngine engine,
        string target,
        string report,
        GraphRunOptions options)
    {
        var temporaryOutputs = new TemporaryOutputs(contract, inputs);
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
            if (target != "Build" && (inputs.OwnedOnly || external.Values.Any(binding => !binding.Packaging)))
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
        var outcome = engine.Execute(contract, inputs, target, report, options);
        if (!outcome.Succeeded)
        {
            return null;
        }
        inputs.VerifyUnchangedInputs();
        CppCliRestore.Verify(contract, contractFiles);
        var temporaryDirectoriesRemoved = outcome.DiscardTemporaryOutputs(temporaryOutputs);
        inputs.VerifyPackagingOutputs(target);
        var verification = new GraphVerification(inputs, temporaryOutputs);
        outcome.Verify(verification, inputs);
        return new BuildExecutionOutcome(
            temporaryDirectoriesRemoved,
            outcome.Evaluation,
            verification.VerifiedRelativeDigests);
    }

    private static PublishedGraphState WriteReportAndPublish(
        GraphContract rawContract,
        GraphContract contract,
        GraphInputs inputs,
        string target,
        string report,
        GraphRunOptions options,
        int? sandboxInputCount,
        SandboxInputs? sandboxReferences,
        RestoredInputs? prepared,
        BuildExecutionOutcome execution)
    {
        var intermediates = inputs.Intermediates(target)
            .OrderBy(item => item.Directory, StringComparer.Ordinal)
            .ThenBy(item => item.Reference, StringComparer.Ordinal)
            .ThenBy(item => item.PublishDirectory, StringComparer.Ordinal)
            .ToArray();
        var buildEvaluation = execution.Evaluation;
        File.WriteAllText(report, JsonSerializer.Serialize(new
        {
            intermediates,
            externalProjects = contract.ExternalProjects?.Keys.Order(StringComparer.Ordinal),
            evaluatedProjects = inputs.Graph.ProjectNodes.Count,
            ownedOnly = inputs.OwnedOnly,
            sandboxInputCount,
            directReferenceCount = sandboxReferences?.Links.References.Count,
            preparedRestore = prepared is not null,
            partitionRestore = options.PartitionAssets is not null && contract.PackageDigests is not { Length: > 0 },
            cachedPackageRestore = options.PartitionAssets is not null && contract.PackageDigests is { Length: > 0 },
            readOnlyPreparedPackages = prepared is not null && !OperatingSystem.IsWindows(),
            temporaryDirectoriesRemoved = execution.TemporaryDirectoriesRemoved,
            buildNodeEvaluations = buildEvaluation?.Evaluations,
            compilerTasks = buildEvaluation?.CompilerTasks,
        }));
        return new PublishedGraphState(rawContract, intermediates, execution.VerifiedRelativeDigests);
    }
}
