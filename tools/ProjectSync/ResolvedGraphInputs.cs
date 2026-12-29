using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Graph;

namespace RulesMSBuild.ProjectSync;

internal sealed record QualifiedGraph(
    Dictionary<ProjectGraphNode, ResolvedGraphInputs> Selections,
    IReadOnlyDictionary<string, string> PostBuildContentDigests)
{
    // The SDK can probe a transitive assembly beside an intermediate DLL.
    // Follow qualified copies to the actual producer across partition boundaries.
    internal Dictionary<string, string> CopySources()
    {
        var sources = Selections.Values.SelectMany(selection => selection.DependencyCopies)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var resolved = new Dictionary<string, string>(sources.Count, StringComparer.Ordinal);
        foreach (var (destination, source) in sources)
        {
            var producer = source;
            for (var i = 0; sources.TryGetValue(producer, out var next); i++)
            {
                if (i >= Selections.Count)
                {
                    throw new InvalidDataException("Cyclic dependency copy: " + destination);
                }
                producer = next;
            }
            resolved.Add(destination, producer);
        }
        return resolved;
    }
}

internal enum ReferenceQualification
{
    FullBuild,
    DirectProjectReferences,
    SdkReferences,
}

internal sealed record ResolvedGraphInputs(Dictionary<string, string> CompilerReferences, Dictionary<string, string> DependencyCopies)
{
    // Evaluation cannot predict reference selection performed by SDK/custom targets.
    // Qualify once in the private offline workspace; ordinary builds use the contract.
    internal static QualifiedGraph Build(EvaluatedGraph evaluation, ProjectCollection collection,
        ProjectGraphNode[] selected, Func<ProjectGraphNode, IEnumerable<string>> products,
        string[] shared, bool singleNode, ReferenceQualification mode)
    {
        var graph = evaluation.Graph;
        var root = evaluation.Root;
        var inputs = evaluation.Inputs.Values.SelectMany(paths => paths).Concat(shared);
        using var profile = SyncProfile.Measure("compiler-inventory");
        if (selected.Length == 0)
        {
            throw new InvalidDataException("Compiler input resolution requires at least one supported reference boundary");
        }
        foreach (var project in graph.ProjectNodes.Select(node => node.ProjectInstance))
        {
            // Worker nodes must consume the evaluated SDK state already qualified
            // by GraphGenerator, rather than reconstructing its targets from disk.
            project.TranslateEntireState = true;
            foreach (var name in new[] { "OutputPath", "IntermediateOutputPath", "TargetPath", "PublishDir" })
            {
                var value = project.GetPropertyValue(name);
                if (value.Length != 0)
                {
                    WorkspaceView.Safe(Path.GetRelativePath(root, PackagingOutputs.OutputDirectory(project, name)).Replace('\\', '/'));
                }
            }
        }
        var declared = inputs.ToHashSet(StringComparer.Ordinal);
        var digests = declared.ToDictionary(path => path, path => Digest(Path.Combine(root, path)), StringComparer.Ordinal);
        var result = RunQualification(graph, collection, root, singleNode, mode);
        var (postBuildContentDigests, postBuildObservations) = VerifyQualification(graph, root, digests);
        return SelectInputs(evaluation, selected, products, shared, mode == ReferenceQualification.DirectProjectReferences, result, postBuildContentDigests, postBuildObservations);
    }

    private static GraphBuildResult RunQualification(ProjectGraph graph, ProjectCollection collection, string root, bool singleNode, ReferenceQualification mode)
    {
        var inferReferences = mode != ReferenceQualification.FullBuild;
        string[] targets = mode switch
        {
            ReferenceQualification.FullBuild => ["Build"],
            ReferenceQualification.DirectProjectReferences => ["ResolveLockFileCopyLocalFiles"],
            // With no project references, the normal SDK resolver and copy targets
            // can consume the restored packages without building any assemblies.
            ReferenceQualification.SdkReferences => ["FindReferenceAssembliesForReferences", "_CopyFilesMarkedCopyLocal"],
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
        var counter = !SyncProfile.Enabled && !inferReferences ? null : new MSBuildEvaluationCounter(trackCompilerTiming: SyncProfile.Enabled, verbosity: LoggerVerbosity.Quiet);
        var oldDirectory = Directory.GetCurrentDirectory();
        var oldPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        GraphBuildResult result;
        try
        {
            Directory.SetCurrentDirectory(root);
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", Path.Combine(root, ".nuget"));
            using var manager = new BuildManager();
            var parameters = new BuildParameters(collection)
            {
                // Match the graph runner's bounded concurrency without forcing
                // extra nodes on a single-CPU execution platform.
                MaxNodeCount = singleNode ? 1 : Math.Clamp(Environment.ProcessorCount, 1, 4),
                EnableNodeReuse = false,
                // Task assemblies remain mapped in an in-process Windows node.
                // Dispose worker nodes before deleting the private package tree.
                DisableInProcNode = OperatingSystem.IsWindows() && !singleNode,
                Loggers = [new Microsoft.Build.Logging.ConsoleLogger(LoggerVerbosity.Minimal)]
            };
            if (counter is not null)
            {
                parameters.Loggers = parameters.Loggers.Append(counter);
            }
            result = SyncProfile.Run("private-build", () => manager.Build(parameters,
                new GraphBuildRequestData(graph, targets, null, BuildRequestDataFlags.ProvideProjectStateAfterBuild)));
        }
        finally
        {
            Directory.SetCurrentDirectory(oldDirectory);
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", oldPackages);
        }
        if (counter is not null && SyncProfile.Enabled)
        {
            // Count private products only when profiling. The intermediate
            // directories include the files written by the preceding Restore.
            var productsOnDisk = graph.ProjectNodes.SelectMany(node => new[] { "OutputPath", "BaseIntermediateOutputPath" }
                .Select(node.ProjectInstance.GetPropertyValue).Where(path => path.Length != 0)
                .Select(path => Full(node.ProjectInstance, path)))
                .Distinct(StringComparer.Ordinal).Where(path => path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && Directory.Exists(path))
                .SelectMany(path => Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)).Distinct(StringComparer.Ordinal)
                .ToArray();
            Console.Error.WriteLine("PROJECT_SYNC_EVALUATION " + System.Text.Json.JsonSerializer.Serialize(new
            {
                qualificationMode = mode.ToString(),
                workerEvaluations = counter.Evaluations,
                compilations = counter.CompilerTasks,
                compilerSeconds = counter.CompilerSeconds,
                productFiles = productsOnDisk.Length,
                productBytes = productsOnDisk.Sum(path => new FileInfo(path).Length)
            }));
        }
        if (inferReferences && counter!.CompilerTasks != 0)
        {
            throw new InvalidDataException("Reference inference unexpectedly invoked a compiler");
        }
        if (result.OverallResult != BuildResultCode.Success)
        {
            var operation = inferReferences ? "Reference inference" : "Compiler input qualification Build";
            throw new InvalidDataException(operation + " failed: " + result.Exception);
        }
        return result;
    }

    private static (Dictionary<string, string> Content, Dictionary<string, string> Observations) VerifyQualification(
        ProjectGraph graph, string root, Dictionary<string, string> digests)
    {
        // Observe each file once again after Build; never reuse pre-Build facts.
        var postBuildContentDigests = new Dictionary<string, string>(digests.Count, StringComparer.Ordinal);
        var postBuildObservations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, digest) in digests)
        {
            var fullPath = Path.Combine(root, path);
            if (!File.Exists(fullPath))
            {
                throw new InvalidDataException("Qualification Build modified a declared input: " + path);
            }
            var observed = FileObservation.Read(fullPath);
            if (observed.Digest != digest)
            {
                throw new InvalidDataException("Qualification Build modified a declared input: " + path);
            }
            postBuildContentDigests[path] = observed.ContentDigest;
            postBuildObservations[fullPath] = observed.Digest;
        }
        // Qualification reads owned compiler/copy products; do not traverse
        // links created by targets when deriving the published contract.
        foreach (var directory in graph.ProjectNodes.SelectMany(node => new[] { "OutputPath", "IntermediateOutputPath" }
            .Where(name => node.ProjectInstance.GetPropertyValue(name).Length != 0)
            .Select(name => PackagingOutputs.OutputDirectory(node.ProjectInstance, name)))
            .Distinct(StringComparer.Ordinal))
        {
            if (Path.Exists(directory))
            {
                _ = NoLinkTree.Entries(directory, "Qualification output symlink: ").Count();
            }
        }
        return (postBuildContentDigests, postBuildObservations);
    }

    private static QualifiedGraph SelectInputs(EvaluatedGraph evaluation, ProjectGraphNode[] selected,
        Func<ProjectGraphNode, IEnumerable<string>> products, string[] shared, bool inferProjectReferences, GraphBuildResult result,
        Dictionary<string, string> postBuildContentDigests, Dictionary<string, string> postBuildObservations)
    {
        var graph = evaluation.Graph;
        var resolver = new ProductResolver(evaluation, products, postBuildObservations);
        var selections = new Dictionary<ProjectGraphNode, ResolvedGraphInputs>();
        foreach (var node in selected)
        {
            // ResolveLockFileCopyLocalFiles runs only on entry points. The other
            // projects are reviewed libraries without copy-local package assets.
            var evaluated = inferProjectReferences && !graph.EntryPointNodes.Contains(node)
                ? node.ProjectInstance : result.ResultsByNode.GetValueOrDefault(node)?.ProjectStateAfterBuild;
            var state = QualificationState.From(evaluated
                ?? throw new InvalidDataException("Missing resolved compiler state: " + resolver.Relative(node.ProjectInstance.FullPath)));
            var closure = evaluation.Dependencies(node).ToHashSet();
            var allowed = evaluation.Inputs[evaluation.Key(node)].Concat(shared).ToHashSet(StringComparer.Ordinal);
            selections.Add(node, resolver.Select(node, state, closure, allowed, inferProjectReferences));
        }
        return new(selections, postBuildContentDigests);
    }

    private sealed class ProductResolver
    {
        private readonly string root;
        private readonly string sdkRoot;
        private readonly HashSet<string> packages;
        private readonly Dictionary<string, string> postBuildObservations;
        private readonly Dictionary<string, ProjectGraphNode[]> owners;
        private readonly OutputOwnershipIndex<ProjectGraphNode> copyOwners;

        internal ProductResolver(EvaluatedGraph evaluation, Func<ProjectGraphNode, IEnumerable<string>> products,
            Dictionary<string, string> observations)
        {
            root = evaluation.Root;
            sdkRoot = evaluation.SdkRoot;
            packages = evaluation.PackageIdentities;
            postBuildObservations = observations;
            var graph = evaluation.Graph;
            owners = graph.ProjectNodes.Where(node => GraphProjectKind.HasAssembly(node.ProjectInstance))
                .SelectMany(node => products(node).Where(path => Path.GetExtension(path) == ".dll").Select(path => (path, node)))
                .GroupBy(pair => pair.path, StringComparer.Ordinal).ToDictionary(group => group.Key,
                    group => group.Select(pair => pair.node).Distinct().ToArray(), StringComparer.Ordinal);
            copyOwners = new OutputOwnershipIndex<ProjectGraphNode>(
                graph.ProjectNodes.Where(node => GraphProjectKind.HasAssembly(node.ProjectInstance) || GraphProjectKind.IsNoTargets(node.ProjectInstance))
                    .SelectMany(node => new[] { "OutputPath", "IntermediateOutputPath" }
                        .Where(name => node.ProjectInstance.GetPropertyValue(name).Length != 0)
                        .Select(name => (node, PackagingOutputs.OutputDirectory(node.ProjectInstance, name)))),
                graph.ProjectNodes.Where(node => GraphProjectKind.HasAssembly(node.ProjectInstance) || GraphProjectKind.IsNoTargets(node.ProjectInstance))
                    .SelectMany(node => products(node).Select(path => (node, path))));
        }

        internal ResolvedGraphInputs Select(ProjectGraphNode node, QualificationState state, HashSet<ProjectGraphNode> closure,
            HashSet<string> allowed, bool inferProjectReferences)
        {
            // Out-of-process result state can omit FullPath. Resolve its item
            // and property values against the original configured graph node.
            var project = node.ProjectInstance;
            var references = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in state.References)
            {
                var path = Full(project, item);
                var owner = Owner(path, closure);
                if (owner is not null)
                {
                    var producer = Relative(owner.ProjectInstance.FullPath);
                    var artifact = Relative(path);
                    if (references.TryGetValue(producer, out var previous) && previous != artifact)
                    {
                        throw new InvalidDataException("Ambiguous configured compiler producer: " + producer);
                    }
                    references[producer] = artifact;
                }
                else if (!IsSdk(path) && !IsPackage(path) && !allowed.Contains(Relative(path)))
                {
                    throw new InvalidDataException("Undeclared resolved compiler input: " + path);
                }
            }
            var copies = new Dictionary<string, string>(StringComparer.Ordinal);
            var target = Full(project, state.TargetPath);
            var output = Path.GetDirectoryName(target)!;
            var publish = state.PublishDir;
            var destinations = publish.Length == 0 ? [output] : new[] { output, Full(project, publish) }.Distinct().ToArray();
            if (inferProjectReferences)
            {
                AddInferredCopies(node, state, closure, references, copies, target, destinations);
                return new(references, copies);
            }
            foreach (var item in state.Copies)
            {
                var path = Full(project, item.Include);
                if (Path.GetExtension(path) is not (".dll" or ".pdb" or ".xml"))
                {
                    continue;
                }
                if (!IsDependencyOutput(path, closure) && !IsPackage(path))
                {
                    if (!IsSdk(path))
                    {
                        throw new InvalidDataException("Unowned resolved dependency copy: " + path);
                    }
                    continue; // SDK copies are covered by the declared SDK inputs.
                }
                var subdirectory = item.Subdirectory.Replace('\\', '/');
                if (subdirectory.Length != 0)
                {
                    WorkspaceView.Safe(subdirectory.TrimEnd('/'));
                }
                foreach (var extension in new[] { Path.GetExtension(path), ".pdb", ".xml" }.Distinct())
                {
                    var source = Path.ChangeExtension(path, extension);
                    var copied = Path.Combine(output, subdirectory, Path.GetFileName(source));
                    if (!File.Exists(source) || !File.Exists(copied))
                    {
                        continue;
                    }
                    if (Path.ChangeExtension(copied, ".dll") == target || PostBuildDigest(source) != PostBuildDigest(copied))
                    {
                        throw new InvalidDataException("Resolved dependency copy conflicts with consumer output: " + copied);
                    }
                    foreach (var destination in destinations)
                    {
                        var relative = Relative(Path.Combine(destination, subdirectory, Path.GetFileName(source)));
                        if (copies.TryGetValue(relative, out var previous) && previous != Relative(source))
                        {
                            throw new InvalidDataException("Ambiguous resolved dependency copy: " + relative);
                        }
                        copies[relative] = Relative(source);
                    }
                }
            }
            return new(references, copies);
        }

        private void AddInferredCopies(ProjectGraphNode node, QualificationState state, HashSet<ProjectGraphNode> closure,
            Dictionary<string, string> references, Dictionary<string, string> copies, string target, string[] destinations)
        {
            var project = node.ProjectInstance;
            foreach (var item in state.Copies)
            {
                var file = Full(project, item.Include);
                if (!IsPackage(file) || !File.Exists(file) || item.Subdirectory.Length != 0 || Path.GetExtension(file) != ".dll")
                {
                    throw new InvalidDataException("Expected a managed package copy: " + file);
                }
                AddCopy(file);
            }
            // The compiler takes direct reference assemblies. The runtime
            // layout includes the entire closure, with direct copies first.
            var direct = node.ProjectReferences.OrderBy(producer => producer.ProjectInstance.FullPath, StringComparer.Ordinal).ToArray();
            foreach (var producer in direct)
            {
                references.Add(Relative(producer.ProjectInstance.FullPath), Relative(producer.ProjectInstance.GetPropertyValue("TargetRefPath")));
            }
            var pending = new Queue<ProjectGraphNode>(direct);
            while (pending.TryDequeue(out var dependency))
            {
                if (closure.Remove(dependency))
                {
                    var assembly = dependency.ProjectInstance.GetPropertyValue("TargetPath");
                    AddCopy(assembly);
                    AddCopy(Path.ChangeExtension(assembly, ".pdb"));
                    foreach (var child in dependency.ProjectReferences)
                    {
                        pending.Enqueue(child);
                    }
                }
            }
            void AddCopy(string file)
            {
                foreach (var directory in destinations)
                {
                    var destination = Path.Combine(directory, Path.GetFileName(file));
                    if (Path.ChangeExtension(destination, ".dll") == target || !copies.TryAdd(Relative(destination), Relative(file)))
                    {
                        throw new InvalidDataException("Conflicting inferred dependency copy: " + destination);
                    }
                }
            }
        }

        private string PostBuildDigest(string fullPath)
        {
            if (!postBuildObservations.TryGetValue(fullPath, out var value))
            {
                value = Digest(fullPath);
                postBuildObservations[fullPath] = value;
            }
            return value;
        }

        internal string Relative(string path) => WorkspaceView.Safe(Path.GetRelativePath(root, path).Replace('\\', '/'));
        private bool IsSdk(string path) => path.StartsWith(sdkRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        private bool IsPackage(string path)
        {
            if (!path.StartsWith(Path.Combine(root, ".nuget") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                return false;
            }
            var parts = Relative(path).Split('/');
            return parts.Length >= 4 && packages.Contains(parts[1] + "/" + parts[2]);
        }
        private ProjectGraphNode? Owner(string path, HashSet<ProjectGraphNode> closure)
        {
            if (!owners.TryGetValue(path, out var candidates))
            {
                return null;
            }
            var matches = candidates.Where(closure.Contains).ToArray();
            if (matches.Length != 1)
            {
                throw new InvalidDataException("Ambiguous or unrelated resolved project product: " + path);
            }
            return matches[0];
        }
        private bool IsDependencyOutput(string path, HashSet<ProjectGraphNode> closure)
        {
            // Transitive copy items may name an already composed dependency
            // layout (B/bin/C.dll), rather than C's original TargetPath.
            var owners = copyOwners.Owners(path).Where(closure.Contains).ToArray();
            if (owners.Length > 1)
            {
                throw new InvalidDataException("Ambiguous resolved dependency output: " + path);
            }
            return owners.Length == 1;
        }
    }

    private static string Full(ProjectInstance project, string value) =>
        Path.GetFullPath(value.Replace('\\', '/'), Path.GetDirectoryName(project.FullPath)!);

    private static string Digest(string path) => FileObservation.Read(path).Digest;
}

internal sealed record QualificationItem(string Include, string Subdirectory);
internal sealed record QualificationState(string TargetPath, string PublishDir, string[] References, QualificationItem[] Copies)
{
    internal static QualificationState From(ProjectInstance state) => new(state.GetPropertyValue("TargetPath"),
        state.GetPropertyValue("PublishDir"), state.GetItems("ReferencePathWithRefAssemblies").Select(item => item.EvaluatedInclude).ToArray(),
        state.GetItems("ReferenceCopyLocalPaths").Select(item => new QualificationItem(item.EvaluatedInclude, item.GetMetadataValue("DestinationSubDirectory"))).ToArray());
}
