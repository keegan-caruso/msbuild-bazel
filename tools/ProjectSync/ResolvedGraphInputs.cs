using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;
using Microsoft.Build.ProjectCache;
using RulesMSBuild.ProjectCache;

namespace RulesMSBuild.ProjectSync;

internal sealed record QualifiedGraph(Dictionary<ProjectGraphNode, ResolvedGraphInputs> Selections, BuildSeed? Seed)
{
    // The SDK can probe a transitive assembly beside an intermediate DLL.
    // Follow qualified copies to the actual producer across partition boundaries.
    internal Dictionary<string, string> CopySources()
    {
        var sources = Selections.Values.SelectMany(selection => selection.DependencyCopies)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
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
            sources[destination] = producer;
        }
        return sources;
    }
}

internal sealed record ResolvedGraphInputs(Dictionary<string, string> CompilerReferences, Dictionary<string, string> DependencyCopies)
{
    // Evaluation cannot predict reference selection performed by SDK/custom targets.
    // Qualify once in the private offline workspace; ordinary builds use the contract.
    internal static QualifiedGraph Build(ProjectGraph graph, ProjectCollection collection,
        string root, string sdkRoot, ProjectGraphNode[] selected, Func<ProjectGraphNode, IEnumerable<string>> products,
        Func<ProjectGraphNode, IEnumerable<ProjectGraphNode>> dependencies, IEnumerable<string> inputs, HashSet<string> packages,
        Func<ProjectGraphNode, IEnumerable<string>> consumerInputs, QualificationOptions? cacheOptions = null,
        Func<ProjectGraphNode, string>? cacheConfiguration = null, IEnumerable<string>? packageDigests = null, QualificationEnvironment? environment = null, bool singleNode = false, bool inferReferences = false)
    {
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
                    WorkspaceView.Safe(Path.GetRelativePath(root, Path.TrimEndingDirectorySeparator(Full(project, value))).Replace('\\', '/'));
                }
            }
        }
        var declared = inputs.ToHashSet(StringComparer.Ordinal);
        if (cacheOptions is not null)
        {
            foreach (var name in new[] { ".nuget", ".graph-tools" })
            {
                var directory = Path.Combine(root, name);
                if (Directory.Exists(directory))
                {
                    declared.UnionWith(Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                        .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')));
                }
            }
        }
        var observations = declared.ToDictionary(path => path, path => FileObservation.Read(Path.Combine(root, path)), StringComparer.Ordinal);
        var digests = observations.ToDictionary(pair => pair.Key, pair => pair.Value.QualificationDigest, StringComparer.Ordinal);
        using var cache = cacheOptions is null ? null : new QualificationCache(new QualificationInputs(graph, root, environment!,
            digests, consumerInputs, products, cacheConfiguration!, packageDigests!, complete: cacheOptions.GraphRunner is not null), cacheOptions);
        var counter = cache is null && !SyncProfile.Enabled && !inferReferences ? null : new QualificationCounter();
        var seedContexts = cacheOptions?.GraphRunner is null ? null : graph.ProjectNodes.ToDictionary(node => node, node => BuildSeedProof.Context(node.ProjectInstance));
        var seedInputs = seedContexts is null ? null : declared.Concat(graph.ProjectNodes
            .Select(node => node.ProjectInstance).Where(project => project.GetPropertyValue("MSBuildProjectExtensionsPath").Length != 0)
            .Select(project => Full(project, project.GetPropertyValue("MSBuildProjectExtensionsPath"))).Distinct(StringComparer.Ordinal)
            .Where(Directory.Exists).SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)).Select(Relative))
            .Distinct(StringComparer.Ordinal).ToDictionary(path => path, path =>
                (observations.TryGetValue(path, out var observed) ? observed : FileObservation.Read(Path.Combine(root, path))).SeedDigest, StringComparer.Ordinal);
        observations.Clear();
        var seedSdk = seedContexts is null ? null : BuildSeedProof.TreeDigest(sdkRoot);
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
                ProjectCacheDescriptor = cache is null ? null : ProjectCacheDescriptor.FromInstance(cache),
                Loggers = [new Microsoft.Build.Logging.ConsoleLogger(Microsoft.Build.Framework.LoggerVerbosity.Minimal)]
            };
            if (counter is not null)
            {
                parameters.Loggers = parameters.Loggers.Append(counter);
            }
            result = SyncProfile.Run("private-build", () => manager.Build(parameters,
                new GraphBuildRequestData(graph, [inferReferences ? "ResolveLockFileCopyLocalFiles" : "Build"], null, BuildRequestDataFlags.ProvideProjectStateAfterBuild)));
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
                workerEvaluations = counter.Evaluations,
                compilations = counter.Compilations,
                productFiles = productsOnDisk.Length,
                productBytes = productsOnDisk.Sum(path => new FileInfo(path).Length)
            }));
        }
        if (inferReferences && counter!.Compilations != 0)
        {
            throw new InvalidDataException("Package resolution unexpectedly invoked a compiler");
        }
        if (result.OverallResult != BuildResultCode.Success)
        {
            throw new InvalidDataException("Compiler input qualification Build failed: " + result.Exception);
        }
        // Observe each file once again after Build; never reuse pre-Build facts.
        var verified = new Dictionary<string, FileObservation>(StringComparer.Ordinal);
        foreach (var (path, digest) in digests)
        {
            if (!File.Exists(Path.Combine(root, path)) || (verified[path] = FileObservation.Read(Path.Combine(root, path))).QualificationDigest != digest)
            {
                throw new InvalidDataException("Qualification Build modified a declared input: " + path);
            }
        }
        foreach (var (path, digest) in seedInputs ?? [])
        {
            if (!File.Exists(Path.Combine(root, path)) ||
                (verified.TryGetValue(path, out var observed) ? observed : FileObservation.Read(Path.Combine(root, path))).SeedDigest != digest)
            {
                throw new InvalidDataException("Qualification Build modified a seeded input: " + path);
            }
        }
        verified.Clear();
        var owners = graph.ProjectNodes.Where(node => GraphProjectKind.HasAssembly(node.ProjectInstance))
            .SelectMany(node => products(node).Where(path => Path.GetExtension(path) == ".dll").Select(path => (path, node)))
            .GroupBy(pair => pair.path, StringComparer.Ordinal).ToDictionary(group => group.Key,
                group => group.Select(pair => pair.node).Distinct().ToArray(), StringComparer.Ordinal);
        var copyOwners = new OutputOwnershipIndex<ProjectGraphNode>(
            graph.ProjectNodes.Where(node => GraphProjectKind.HasAssembly(node.ProjectInstance) || GraphProjectKind.IsNoTargets(node.ProjectInstance))
                .SelectMany(node => new[] { "OutputPath", "IntermediateOutputPath" }.Select(node.ProjectInstance.GetPropertyValue)
                    .Where(value => value.Length != 0).Select(value => (node, Path.TrimEndingDirectorySeparator(Full(node.ProjectInstance, value))))),
            graph.ProjectNodes.Where(node => GraphProjectKind.HasAssembly(node.ProjectInstance) || GraphProjectKind.IsNoTargets(node.ProjectInstance))
                .SelectMany(node => products(node).Select(path => (node, path))));
        var selections = new Dictionary<ProjectGraphNode, ResolvedGraphInputs>();
        foreach (var node in selected)
        {
            // ResolveLockFileCopyLocalFiles runs only on entry points. The other
            // projects are reviewed libraries without copy-local package assets.
            var evaluated = inferReferences && !graph.EntryPointNodes.Contains(node)
                ? node.ProjectInstance : result.ResultsByNode.GetValueOrDefault(node)?.ProjectStateAfterBuild;
            var state = cache is null ? QualificationState.From(evaluated
                ?? throw new InvalidDataException("Missing resolved compiler state: " + Relative(node.ProjectInstance.FullPath))) : cache.State(node, result);
            var closure = dependencies(node).ToHashSet();
            var allowed = consumerInputs(node).ToHashSet(StringComparer.Ordinal);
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
            if (inferReferences)
            {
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
                selections.Add(node, new(references, copies));
                continue;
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
                    continue; // SDK copies retain SDK input hashes and fixed snapshot payloads.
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
                    if (Path.ChangeExtension(copied, ".dll") == target || Digest(source) != Digest(copied))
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
            selections.Add(node, new(references, copies));
        }
        cache?.Save(result, counter!.Compilations);
        BuildSeed? seed = null;
        if (seedContexts is not null)
        {
            var files = graph.ProjectNodes
                .SelectMany(node => (GraphProjectKind.HasAssembly(node.ProjectInstance) ? new[] { "OutputPath", "IntermediateOutputPath" } : []).Select(node.ProjectInstance.GetPropertyValue)
                    .Where(value => value.Length != 0).Select(value => Full(node.ProjectInstance, value))
                    .Where(Directory.Exists).SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                    .Concat(products(node).Where(File.Exists))).Distinct(StringComparer.Ordinal);
            seed = new BuildSeed(BuildSeedProof.Version, root, sdkRoot, seedSdk!, seedInputs!, files.ToDictionary(path => Relative(path), BuildSeedProof.Digest, StringComparer.Ordinal),
                graph.ProjectNodes.Select(Describe).ToArray());

            SeedProject Describe(ProjectGraphNode node)
            {
                var requested = cache!.Requested(node);
                if (!GraphProjectKind.HasAssembly(node.ProjectInstance) || requested.Length == 0)
                {
                    return new(ConfiguredProjectKey.Create(node.ProjectInstance), seedContexts[node], [], [], []);
                }
                return new(ConfiguredProjectKey.Create(node.ProjectInstance), seedContexts[node], requested,
                    cache.Results(node, result).Select(target => new SeedTarget(target.Name,
                        target.Items.Select(item => new SeedItem(item.Include, item.Metadata)).ToArray())).ToArray(),
                    cache.State(node, result).References);
            }
        }
        return new(selections, seed);

        string Relative(string path) => WorkspaceView.Safe(Path.GetRelativePath(root, path).Replace('\\', '/'));
        bool IsSdk(string path) => path.StartsWith(sdkRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        bool IsPackage(string path)
        {
            if (!path.StartsWith(Path.Combine(root, ".nuget") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                return false;
            }
            var parts = Relative(path).Split('/');
            return parts.Length >= 4 && packages.Contains(parts[1] + "/" + parts[2]);
        }
        ProjectGraphNode? Owner(string path, HashSet<ProjectGraphNode> closure)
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
        bool IsDependencyOutput(string path, HashSet<ProjectGraphNode> closure)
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

    private static string Digest(string path) => FileObservation.Read(path).QualificationDigest;
}
