using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// Only the evaluated project knows which owned directory is IntermediateOutputPath.
// Send workspace-relative hints across the sandbox boundary. They can partition
// contract-owned outputs, never authorize additional paths from the staging tree.
internal sealed record IntermediateOutput(string Directory, string? Reference, string? PublishDirectory);

internal sealed record PublishedGraphState(
    GraphContract Contract,
    IntermediateOutput[] Intermediates,
    IReadOnlyDictionary<string, string> OutputDigests);

internal sealed record PublicationRequest(
    string ContractPath, string Staging, string Output, string TargetName, bool RetainIntermediates,
    string? PlanPath = null, string? SandboxRoot = null, InputLinks? Inputs = null, PublishedGraphState? Handoff = null);

internal static class GraphPublication
{
    private sealed record Report(IntermediateOutput[]? intermediates);

    private sealed record Plan(string[] Files, string[] Directories, Dictionary<string, string[]>? Copies = null, string[]? References = null,
        Dictionary<string, Dictionary<string, string>>? Versions = null, Dictionary<string, string>? Indirect = null, bool Grouped = false,
        string[]? OmittedDirectories = null, Dictionary<string, string[]>? GroupedOutputs = null,
        Dictionary<string, string[]>? GroupedOwners = null);

    private sealed record Producer(string Path, string Framework);

    // Grouped plans carry each owned product once. Keep one ordered producer
    // table and exclude a destination's own products while enumerating it.
    private sealed class CopyCandidates(Dictionary<string, string[]> directories, Producer[]? shared = null,
        Dictionary<string, string[]>? owners = null)
    {
        internal IEnumerable<string> ForDirectory(string directory)
        {
            if (!directories.TryGetValue(directory, out var own))
            {
                return [];
            }
            // Match runtime_copy_candidate in graph_artifacts.bzl. The copy index
            // contains basenames, so only one inner build can supply each DLL.
            var framework = owners?[directory][1];
            return shared is null ? own : shared
                .Where(file => file.Framework.Length == 0 || file.Framework == framework)
                .Select(file => file.Path).Where(path => !own.Contains(path, StringComparer.Ordinal));
        }

        internal IEnumerable<string> Directories => directories.Keys;

        internal static CopyCandidates Create(Plan plan, GraphContract contract, HashSet<string> ownedDirectories)
        {
            if (plan.GroupedOutputs is not { } outputs)
            {
                return new(plan.Copies ?? []);
            }
            if (!plan.Grouped || plan.Copies is not null)
            {
                throw new InvalidDataException("Grouped outputs require Grouped without Copies");
            }
            var selected = plan.Directories.ToHashSet(StringComparer.Ordinal);
            var omitted = (plan.OmittedDirectories ?? []).ToHashSet(StringComparer.Ordinal);
            var expected = selected.Concat(omitted).ToHashSet(StringComparer.Ordinal);
            if (selected.Count != plan.Directories.Length || selected.Overlaps(omitted) || !expected.SetEquals(outputs.Keys))
            {
                throw new InvalidDataException("Grouped output directories must match selected and omitted runtime directories");
            }
            var files = plan.Files.ToHashSet(StringComparer.Ordinal);
            var owners = plan.GroupedOwners;
            if (owners is not null && (!expected.SetEquals(owners.Keys) ||
                owners.Values.Any(pair => pair is not { Length: 2 } || string.IsNullOrEmpty(pair[0]) || string.IsNullOrEmpty(pair[1]))))
            {
                throw new InvalidDataException("Expected a project and framework for each grouped output");
            }
            var multi = owners?.Values.CountBy(pair => pair[0], StringComparer.Ordinal)
                .Where(pair => pair.Value > 1).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            var configurations = new HashSet<(string Name, string Framework)>();
            var producers = new Dictionary<string, Producer>(StringComparer.Ordinal);
            void AddProducer(string path, string project, string framework)
            {
                var name = Path.GetFileName(path);
                if (string.IsNullOrEmpty(path) || !RelativePathComponents.IsSafeRelative(path) ||
                    (!names.TryAdd(name, project) && names[name] != project) || !configurations.Add((name, framework)) ||
                    !producers.TryAdd(path, new(path, framework)))
                {
                    throw new InvalidDataException("Invalid or conflicting grouped output producer: " + path);
                }
            }
            foreach (var (directory, pair) in outputs)
            {
                if (!RelativePathComponents.IsSafeRelative(directory) || !ownedDirectories.Contains(directory) ||
                    Parents(directory).Any(expected.Contains) || pair is not { Length: 2 } || string.IsNullOrEmpty(pair[0]) ||
                    !pair[0].EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    Path.ChangeExtension(pair[0], ".pdb") != pair[1])
                {
                    throw new InvalidDataException("Invalid grouped output directory or products: " + directory);
                }
                foreach (var path in pair)
                {
                    if (path is null || !files.Contains(path) || Path.GetDirectoryName(path)?.Replace('\\', '/') != directory)
                    {
                        throw new InvalidDataException("Undeclared grouped output product: " + path);
                    }
                    var project = owners?[directory][0] ?? directory;
                    AddProducer(path, project, multi?.Contains(project) == true ? owners![directory][1] : "");
                }
            }
            foreach (var (project, external) in contract.ExternalProjects ?? [])
            {
                foreach (var binding in external.Configurations())
                {
                    var framework = external.AdditionalFrameworks is { Length: > 0 } ? binding.Framework : "";
                    AddProducer(binding.Implementation, project, framework);
                    if (binding.Symbols != "")
                    {
                        AddProducer(binding.Symbols, project, framework);
                    }
                }
            }
            foreach (var file in plan.Files)
            {
                if (expected.Contains(Path.GetDirectoryName(file)?.Replace('\\', '/') ?? "") &&
                    names.ContainsKey(Path.GetFileName(file)) && !producers.ContainsKey(file))
                {
                    throw new InvalidDataException("Conflicting grouped runtime copy: " + file);
                }
            }
            if (owners is not null)
            {
                foreach (var (destination, source) in contract.Projects.Values.SelectMany(project => project.AllDependencyCopies()))
                {
                    var directory = Path.GetDirectoryName(destination)?.Replace('\\', '/') ?? "";
                    if (owners.TryGetValue(directory, out var owner) && producers.TryGetValue(source, out var producer) &&
                        producer.Framework.Length != 0 && owner[1] != producer.Framework)
                    {
                        throw new InvalidDataException("Grouped runtime copy requires a matching target framework: " + destination);
                    }
                }
            }
            return new(outputs, producers.Values.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray(), owners);
        }
    }

    internal static void Publish(PublicationRequest request)
    {
        var (contractPath, staging, output, targetName, retainIntermediates, planPath, sandboxRoot, inputs, handoff) = request;
        var contract = handoff?.Contract
            ?? JsonSerializer.Deserialize<GraphContract>(File.ReadAllText(contractPath))
            ?? throw new InvalidDataException("Missing graph publication contract");
        var source = new ContractFiles(sandboxRoot ?? Path.Combine(staging, "workspace"), staging, inputs);
        var split = planPath is not null;
        if (!split && contract.ExternalProjects is { Count: > 0 })
        {
            throw new InvalidDataException("External project publication requires split outputs");
        }
        var products = new ContractFiles(Path.Combine(output, split ? "other" : "workspace"), output);
        Directory.CreateDirectory(products.Root);
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, project) in contract.ForTarget(targetName).Projects)
        {
            if (contract.ExternalProjects?.ContainsKey(path) == true)
            {
                continue;
            }
            directories.UnionWith(project.AllOutputDirectories());
            files.UnionWith(project.AllOutputFiles());
        }

        IntermediateOutput[] intermediateItems;
        if (handoff is not null)
        {
            intermediateItems = handoff.Intermediates;
        }
        else
        {
            var reportPath = Path.Combine(staging, "report.json");
            var report = JsonSerializer.Deserialize<Report>(File.ReadAllText(reportPath))
                ?? throw new InvalidDataException("Missing graph publication report");
            intermediateItems = report.intermediates ?? [];
        }
        var intermediateRoots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in intermediateItems)
        {
            if (!directories.Contains(item.Directory))
            {
                throw new InvalidDataException("Undeclared graph intermediate directory: " + item.Directory);
            }
            intermediateRoots.Add(item.Directory);
            // Reference assemblies and nested PublishDir are still products.
            var prefix = item.Directory + "/";
            if (item.PublishDirectory?.StartsWith(prefix, StringComparison.Ordinal) == true)
            {
                directories.Add(item.PublishDirectory);
            }
            if (item.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true)
            {
                files.Add(item.Reference);
            }
        }

        // Publish nested products and explicit files (including Pack archives)
        // before discarding or separately retaining the rest of the intermediates.
        directories.ExceptWith(intermediateRoots);
        Plan? plan = null;
        CopyCandidates? copies = null;
        var omitted = new HashSet<string>(StringComparer.Ordinal);
        if (split)
        {
            if (targetName is not ("Build" or "Pack" or "Publish"))
            {
                throw new InvalidDataException("Split outputs require Build, Pack or Publish");
            }
            plan = JsonSerializer.Deserialize<Plan>(File.ReadAllText(planPath!))
                ?? throw new InvalidDataException("Missing artifact publication plan");
            if (plan.OmittedDirectories is { Length: > 0 } omittedDirectories)
            {
                var selected = plan.Directories.ToHashSet(StringComparer.Ordinal);
                var selectedParents = plan.Directories.SelectMany(Parents).ToHashSet(StringComparer.Ordinal);
                var ownedParents = directories.SelectMany(Parents).ToHashSet(StringComparer.Ordinal);
                var intermediateParents = intermediateRoots.SelectMany(Parents).ToHashSet(StringComparer.Ordinal);
                foreach (var directory in omittedDirectories)
                {
                    if (!RelativePathComponents.IsSafeRelative(directory) || !directories.Contains(directory) ||
                        !omitted.Add(directory) || selected.Contains(directory) || selectedParents.Contains(directory) ||
                        ownedParents.Contains(directory) || intermediateParents.Contains(directory) ||
                        Parents(directory).Any(parent => selected.Contains(parent) || directories.Contains(parent) || intermediateRoots.Contains(parent)))
                    {
                        throw new InvalidDataException("Invalid omitted runtime directory, rerun sync: " + directory);
                    }
                }
                // Exact file products remain public even inside an omitted layout.
                // The validated owned root proves these are products, not inputs.
                // All other files stay private, including dependency copies.
                files.UnionWith(plan.Files.Where(file => Parents(file).Any(omitted.Contains)));
            }
            copies = CopyCandidates.Create(plan, contract, directories);
        }
        foreach (var directory in directories.OrderBy(path => path.Length))
        {
            if (!omitted.Contains(directory))
            {
                MoveDirectory(source, products, directory);
            }
        }
        // Exact products outside the retained directory trees already have
        // verified ownership. Avoid staging them in other/ just to move them
        // back out, which leaves a public tree of synthetic parent directories.
        var direct = omitted.Count == 0 ? null :
            files.Intersect(plan!.Files, StringComparer.Ordinal)
                .Where(file => !Parents(file).Any(parent => directories.Contains(parent) && !omitted.Contains(parent)))
                .ToHashSet(StringComparer.Ordinal);
        var artifacts = plan is null ? null : new ContractFiles(Path.Combine(output, "files"), output);
        foreach (var file in files)
        {
            var separated = direct?.Contains(file) == true;
            MoveFile(source, separated ? artifacts! : products, file, required: separated);
        }
        if (plan is not null)
        {
            PublishSplit(request, contract, source, products, artifacts!, plan, copies!, direct);
        }
        if (retainIntermediates)
        {
            var intermediates = new ContractFiles(Path.Combine(output, "intermediates"), output);
            Directory.CreateDirectory(intermediates.Root);
            foreach (var directory in intermediateRoots)
            {
                MoveDirectory(source, intermediates, directory);
            }
        }
        foreach (var name in new[] { "report.json", "report.binlog" })
        {
            var path = Path.Combine(staging, name);
            if (File.Exists(path))
            {
                File.Move(path, Path.Combine(output, name));
            }
        }
    }

    private static IEnumerable<string> Parents(string path)
    {
        for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
        {
            yield return path[..slash];
        }
    }

    private static void PublishSplit(PublicationRequest request, GraphContract contract, ContractFiles source, ContractFiles products, ContractFiles artifacts, Plan plan, CopyCandidates copies, HashSet<string>? direct)
    {
        var output = request.Output;
        // Partition only the products already selected by the ownership contract.
        // A stale plan cannot promote staged inputs or private intermediates.
        var extras = new ContractFiles(Path.Combine(output, "extras"), output);
        foreach (var file in plan.Files)
        {
            if (direct?.Remove(file) != true)
            {
                MoveFile(products, artifacts, file, required: true);
            }
        }
        PublishReferences(plan, copies, contract, source, artifacts, output);
        foreach (var directory in plan.Directories)
        {
            var destination = extras.Resolve(directory);
            // Bazel may have pre-created this empty tree artifact.
            if (Directory.Exists(destination))
            {
                Directory.Delete(destination);
            }
            MoveDirectory(products, extras, directory);
            Directory.CreateDirectory(destination);
        }
        if (copies.Directories.Any() || contract.ExternalProjects is { Count: > 0 })
        {
            CompactCopies(contract, plan, copies, source, artifacts, extras, new ContractFiles(Path.Combine(output, "copies"), output), request.Handoff?.OutputDigests);
        }
    }

    private static void PublishReferences(Plan plan, CopyCandidates copies, GraphContract contract, ContractFiles source, ContractFiles artifacts, string output)
    {
        if (plan.Versions?.Keys.Except(plan.References ?? [], StringComparer.Ordinal).FirstOrDefault() is { } unknown)
        {
            throw new InvalidDataException("Undeclared versioned assembly: " + unknown);
        }
        var planFiles = plan.Files.ToHashSet(StringComparer.Ordinal);
        var identityCache = new Dictionary<string, string>(StringComparer.Ordinal);
        if (plan.References is { Length: > 0 })
        {
            var references = new ContractFiles(Path.Combine(output, "references"), output);
            foreach (var implementation in plan.References)
            {
                if (!planFiles.Contains(implementation) || !implementation.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Undeclared assembly reference source: " + implementation);
                }
                var destination = references.Resolve(implementation + ".json");
                var implDir = Path.GetDirectoryName(implementation)!.Replace('\\', '/');
                var candidates = copies.ForDirectory(implDir);
                if (plan.Grouped)
                {
                    // Group declarations are a superset of evaluated conditional dependencies.
                    var known = contract.Projects.Values.SelectMany(project => project.AllDependencyCopies())
                        .Where(copy => Path.GetDirectoryName(copy.Key)?.Replace('\\', '/') == implDir)
                        .Select(copy => copy.Value).ToHashSet(StringComparer.Ordinal);
                    candidates = candidates.Where(known.Contains);
                }
                var versions = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (child, reference) in (plan.Versions?.GetValueOrDefault(implementation) ?? []).OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    if (contract.ExternalProjects?.TryGetValue(child, out var binding) == true)
                    {
                        versions[child] = PartitionMetadata.RuntimeIdentity(source.Resolve(binding.ReferenceInput), identityCache);
                    }
                    else if (planFiles.Contains(reference))
                    {
                        versions[child] = PartitionMetadata.RuntimeIdentity(artifacts.Resolve(reference), identityCache);
                    }
                    else
                    {
                        throw new InvalidDataException("Undeclared assembly version source: " + reference);
                    }
                }
                PartitionMetadata.WriteDependencies(artifacts.Resolve(implementation), candidates.ToArray(), destination, versions);
            }
        }
        if (plan.Indirect is { Count: > 0 })
        {
            File.WriteAllLines(Path.Combine(output, "unused.txt"), PartitionMetadata.Unused(contract, source, plan.Indirect, identityCache));
        }
    }

    // Candidates from sync are an upper bound. Record only copies that were
    // actually produced and can be replaced without changing the SDK layout.
    private static void CompactCopies(
        GraphContract contract,
        Plan plan,
        CopyCandidates copies,
        ContractFiles workspace,
        ContractFiles artifacts,
        ContractFiles extras,
        ContractFiles indexes,
        IReadOnlyDictionary<string, string>? verifiedDigests)
    {
        var declared = new HashSet<KeyValuePair<string, string>>();
        foreach (var project in contract.Projects.Values)
        {
            declared.UnionWith(project.AllDependencyCopies());
        }
        var directories = plan.Directories.ToHashSet(StringComparer.Ordinal);
        var omitted = (plan.OmittedDirectories ?? []).ToHashSet(StringComparer.Ordinal);
        var sources = artifacts.ResolveInputs(plan.Files);
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        var externalDigests = new Dictionary<string, string>(StringComparer.Ordinal);
        var external = new Dictionary<string, ExternalProject>(StringComparer.Ordinal);
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (contract.ExternalProjects is { Count: > 0 } bindings)
        {
            foreach (var binding in bindings.Values.SelectMany(project => project.Configurations()))
            {
                external.Add(binding.Implementation, binding);
                if (binding.Symbols.Length != 0)
                {
                    external.Add(binding.Symbols, binding);
                }
            }
            // Fail closed if a stale plan omits a copy or an entire index.
            foreach (var (destination, producer) in declared)
            {
                var slash = destination.LastIndexOf('/');
                if (slash > 0 && external.ContainsKey(producer) &&
                    (directories.Contains(destination[..slash]) || omitted.Contains(destination[..slash])))
                {
                    required.Add(destination);
                }
            }
        }
        string ExternalDigest(string input)
        {
            if (!externalDigests.TryGetValue(input, out var digest))
            {
                digest = verifiedDigests?.GetValueOrDefault(input)
                    ?? ContractFiles.Digest(workspace.Resolve(input));
                externalDigests.Add(input, digest);
            }
            return digest;
        }
        foreach (var directory in copies.Directories)
        {
            var selected = directories.Contains(directory);
            if (!selected && !omitted.Contains(directory))
            {
                throw new InvalidDataException("Undeclared runtime copy directory, rerun sync: " + directory);
            }
            var matched = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var source in copies.ForDirectory(directory))
            {
                var name = Path.GetFileName(source);
                var destination = directory + "/" + name;
                var declaredCopy = declared.Contains(new(destination, source));
                if (plan.Grouped && !declaredCopy)
                {
                    if (external.ContainsKey(source) && File.Exists((selected ? extras : workspace).Resolve(destination)))
                    {
                        throw new InvalidDataException("Undeclared external runtime copy: " + destination);
                    }
                    continue;
                }
                if (!declaredCopy || sources.ContainsKey(destination))
                {
                    throw new InvalidDataException("Undeclared runtime copy, rerun sync: " + destination);
                }
                if (!selected)
                {
                    if (!external.ContainsKey(source) && !sources.ContainsKey(source))
                    {
                        throw new InvalidDataException("Undeclared runtime copy, rerun sync: " + destination);
                    }
                    required.Remove(destination);
                    continue;
                }
                var copy = extras.Resolve(destination);
                if (external.TryGetValue(source, out var binding))
                {
                    required.Remove(destination);
                    if (File.Exists(copy))
                    {
                        var copyDigest = verifiedDigests?.GetValueOrDefault(destination) ?? ContractFiles.Digest(copy);
                        // The compiler-facing DLL is private to this action. The
                        // layout uses the producer's real DLL and associated PDB.
                        if ((source != binding.Implementation && !binding.Packaging) || copyDigest != ExternalDigest(".graph-refs/" + source))
                        {
                            throw new InvalidDataException("Unexpected external runtime copy: " + destination);
                        }
                        File.Delete(copy);
                        matched.Add(name);
                        if (binding.Symbols.Length != 0 && !binding.Packaging)
                        {
                            matched.Add(Path.GetFileName(binding.Symbols));
                        }
                    }
                    continue;
                }
                if (!sources.TryGetValue(source, out var original))
                {
                    throw new InvalidDataException("Undeclared runtime copy, rerun sync: " + destination);
                }
                if (!File.Exists(copy) || new FileInfo(copy).Length != new FileInfo(original).Length ||
                    (!OperatingSystem.IsWindows() && File.GetUnixFileMode(copy) != File.GetUnixFileMode(original)))
                {
                    continue;
                }
                if (!digests.TryGetValue(source, out var digest))
                {
                    digest = verifiedDigests?.GetValueOrDefault(source) ?? ContractFiles.Digest(original);
                    digests.Add(source, digest);
                }
                var actualCopyDigest = verifiedDigests?.GetValueOrDefault(destination) ?? ContractFiles.Digest(copy);
                if (actualCopyDigest == digest)
                {
                    File.Delete(copy);
                    matched.Add(name);
                }
            }
            if (selected)
            {
                var index = indexes.Resolve(directory + ".json");
                Directory.CreateDirectory(Path.GetDirectoryName(index)!);
                File.WriteAllText(index, JsonSerializer.Serialize(matched));
            }
        }
        if (required.Count != 0)
        {
            throw new InvalidDataException("Missing external runtime copy, rerun sync: " + required.First());
        }
    }

    private static void MoveDirectory(ContractFiles source, ContractFiles destination, string relative)
    {
        var path = source.Resolve(relative);
        if (Directory.Exists(path))
        {
            var target = destination.Resolve(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(path, target);
        }
    }

    private static void MoveFile(ContractFiles source, ContractFiles destination, string relative, bool required = false)
    {
        var path = source.Resolve(relative);
        if (!required && !File.Exists(path))
        {
            return;
        }
        var target = destination.Resolve(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try
        {
            File.Move(path, target);
        }
        catch (IOException error) when (required && error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("Missing declared assembly product, rerun sync: " + relative, error);
        }
    }
}
