namespace RulesMSBuild.GraphBuild;

internal sealed record SandboxBuildRequest(string Sdk, string Contract, string Output, string Plan, string[] References);

// Local Build. MSBuild writes to real directories in the disposable
// sandbox. Only the files declared by the Bazel action are read through links.
internal static class SandboxBuild
{
    internal static int Run(SandboxBuildRequest request)
    {
        if (request.References.Length % 2 != 0)
        {
            throw new InvalidDataException("Expected SDK, contract, output, plan and reference path pairs");
        }
        var root = Directory.GetCurrentDirectory();
        var sdk = Path.GetFullPath(request.Sdk);
        var contract = Path.GetFullPath(request.Contract);
        var output = Path.GetFullPath(request.Output);
        var plan = Path.GetFullPath(request.Plan);
        var scratch = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_ROOT", sdk);
            Environment.SetEnvironmentVariable("PATH", IsolatedDotnet.SearchPath(sdk));
            foreach (var key in new[] { "DOTNET_CLI_HOME", "HOME", "TMPDIR" })
            {
                Environment.SetEnvironmentVariable(key, scratch);
            }
            var inputs = new SandboxInputs(request.References);
            var result = GraphRunner.Run(new("action", root, contract, Path.Combine(scratch, "report.json")),
                GraphRunOptions.TakeFromEnvironment(), out var published, sandboxReferences: inputs);
            if (result == 0)
            {
                GraphPublication.Publish(new(contract, scratch, output, "Build", false, plan, root, inputs.Links, published));
            }
            return result;
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static void RequireSandbox(string root)
    {
        // A standalone action can see a symlink forest pointing into the checkout.
        // Refuse to run outside a sandboxed execroot, without coupling to
        // specific Bazel sandbox strategy names or nesting depths.
        if (OperatingSystem.IsWindows())
        {
            throw new InvalidDataException("sandbox_inputs requires a local Bazel sandbox");
        }
        var workspace = new DirectoryInfo(root);
        if (workspace.Parent?.Name != "execroot")
        {
            throw new InvalidDataException("sandbox_inputs requires a local Bazel sandbox");
        }
        for (var ancestor = workspace.Parent.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor.Name == "execroot")
            {
                break;
            }
            if (ancestor.Name == "sandbox")
            {
                return;
            }
        }
        throw new InvalidDataException("sandbox_inputs requires a local Bazel sandbox");
    }

    private static string ResolveSandboxLink(string root, string linkPath, string diagnosticPath, string expectedSuffix, bool sourceInput, ref string? outerRoot)
    {
        var link = new FileInfo(linkPath).LinkTarget;
        if (link is null)
        {
            throw new InvalidDataException((sourceInput ? "Expected a regular sandbox source: " : "Expected a regular sandbox reference: ") + diagnosticPath);
        }
        if (!Path.IsPathRooted(link))
        {
            throw new InvalidDataException("Sandbox input link changed: " + diagnosticPath);
        }
        var target = Path.GetFullPath(link);
        var suffix = "/" + expectedSuffix;
        if (target != link || !target.EndsWith(suffix, StringComparison.Ordinal) || target.Length <= suffix.Length)
        {
            throw new InvalidDataException("Sandbox input link changed: " + diagnosticPath);
        }
        var candidateOuter = Path.TrimEndingDirectorySeparator(target[..^suffix.Length]);
        if (candidateOuter == root ||
            candidateOuter.StartsWith(root + "/", StringComparison.Ordinal) ||
            root.StartsWith(candidateOuter + "/", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Sandbox input link changed: " + diagnosticPath);
        }
        if (outerRoot is null)
        {
            outerRoot = candidateOuter;
        }
        else if (!string.Equals(outerRoot, candidateOuter, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Sandbox input link changed: " + diagnosticPath);
        }
        // Top-level files in the outer execroot are themselves forest links.
        if (!File.Exists(target) || (!sourceInput || expectedSuffix.Contains('/')) && new FileInfo(target).LinkTarget is not null)
        {
            throw new InvalidDataException((sourceInput ? "Expected a regular sandbox source: " : "Expected a regular sandbox reference: ") + diagnosticPath);
        }
        return target;
    }

    internal static InputLinks Prepare(GraphContract contract, string root, SandboxInputs sandbox, bool restored)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        RequireSandbox(normalizedRoot);
        var locked = restored && contract.PackageDigests is { Length: > 0 } && contract.PartitionReferences is not null;
        var group = restored && contract.GroupRestoreEligible == true && contract.PackageDigests is not { Length: > 0 };
        if ((!contract.BatchRestoreEligible && !locked && !group) || contract.ExternalProjects is null || contract.InputDirectories is { Length: > 0 } ||
            contract.TemporaryDirectories is { Length: > 0 } || contract.SharedInputs.Any(path =>
                path != "global.json" && !(locked && NuGetLocks.IsLockFile(path))))
        {
            throw new InvalidDataException("sandbox_inputs requires a plain synchronized SDK selection");
        }
        var links = sandbox.Links;
        var referencePaths = sandbox.Pairs;
        // SDK probing of implementation assemblies still requires adjacent DLLs.
        var direct = restored && contract.PartitionReferences is not null &&
            contract.ExternalProjects.Values.All(binding => !binding.ResolveDependencies || binding.ReferenceOnly);
        var references = contract.ExternalProjects.Values.SelectMany(project => project.Inputs()).ToHashSet(StringComparer.Ordinal);
        // Bazel analysis stages candidate metadata before Sync selects the
        // exact external bindings. Only the selected metadata can be read.
        var unusedGroupMetadata = contract.GroupRestoreEligible.HasValue
            ? contract.ExternalProjects.Values.Where(project => !project.ReferenceOnly)
                .Select(project => project.DependenciesPath).ToHashSet(StringComparer.Ordinal)
            : [];
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new ContractFiles(normalizedRoot, normalizedRoot, links);
        var inputs = contract.SharedInputs.ToHashSet(StringComparer.Ordinal);
        var folders = new SandboxProjectFolders();
        foreach (var (project, declaration) in contract.Projects)
        {
            if (declaration.Configurations is not [var configuration] || declaration.OutputDirectories.Length != 0 ||
                !folders.TryAdd(project, configuration.OutputDirectories))
            {
                throw new InvalidDataException("sandbox_inputs requires disjoint project folders with standard bin and obj directories: " + project);
            }
            var folder = Path.GetDirectoryName(project);
            inputs.Add(project);
            inputs.UnionWith(declaration.Inputs);
            inputs.UnionWith(configuration.Inputs);
            foreach (var name in new[] { "bin", "obj" })
            {
                if (Path.Exists(files.Resolve(folder + "/" + name)))
                {
                    throw new InvalidDataException("Expected an empty sandbox output path: " + project);
                }
            }
        }
        foreach (var name in new[] { ".nuget", ".package-source", ".graph-refs", ".graph-tools" })
        {
            if (Path.Exists(files.Resolve(name)))
            {
                throw new InvalidDataException("Unexpected sandbox state: " + name);
            }
        }
        inputs.ExceptWith(references);
        string? outerRoot = null;
        var checkedParents = new HashSet<string>(StringComparer.Ordinal) { normalizedRoot };
        for (var i = 0; i < referencePaths.Length; i += 2)
        {
            var path = referencePaths[i];
            var relative = referencePaths[i + 1];
            var generated = path.EndsWith(".cs", StringComparison.Ordinal) && relative.EndsWith(".cs", StringComparison.Ordinal) &&
                SandboxProjectFolders.IsWorkspacePath(relative) && !contract.Projects.ContainsKey(relative) &&
                contract.DefinitionDigests?.ContainsKey(relative) != true && inputs.Remove(relative);
            var required = generated || references.Remove(relative);
            if ((!required && !unusedGroupMetadata.Remove(relative)) || !path.StartsWith("bazel-out/", StringComparison.Ordinal) ||
                !RelativePathComponents.IsSafeRelative(path))
            {
                throw new InvalidDataException("Unexpected sandbox reference: " + relative);
            }
            if (!required)
            {
                continue;
            }
            if (!RelativePathComponents.IsSafeRelative(relative))
            {
                throw new InvalidDataException("Unsafe sandbox reference: " + relative);
            }
            var linkPath = Path.Combine(normalizedRoot, path);
            ContractFiles.RequireRealParents(normalizedRoot, linkPath, relative, checkedParents);
            var target = ResolveSandboxLink(normalizedRoot, linkPath, relative, path, sourceInput: false, ref outerRoot);
            links.Add(relative, target);
            if (generated && Path.Exists(files.Resolve(relative)))
            {
                throw new InvalidDataException("Expected an empty sandbox input path: " + relative);
            }
            if (direct && !generated)
            {
                links.AddReference(relative, linkPath);
            }
            else
            {
                aliases.Add(relative, target);
            }
        }
        foreach (var relative in inputs)
        {
            if (!RelativePathComponents.IsSafeRelative(relative) || relative.StartsWith("bazel-out/", StringComparison.Ordinal) ||
                relative.StartsWith("external/", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Unsafe sandbox input: " + relative);
            }
            var linkPath = Path.Combine(normalizedRoot, relative);
            ContractFiles.RequireRealParents(normalizedRoot, linkPath, relative, checkedParents);
            var target = ResolveSandboxLink(normalizedRoot, linkPath, relative, relative, sourceInput: true, ref outerRoot);
            links.Add(relative, target);
        }
        if (references.Count != 0)
        {
            throw new InvalidDataException("Missing sandbox references");
        }
        // Preserve SDK adjacency without copying the declared files. Use the
        // verified absolute targets, so aliases never chain through other links.
        foreach (var (relative, target) in aliases)
        {
            var destination = files.Resolve(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.CreateSymbolicLink(destination, target);
            if (relative.StartsWith(".graph-refs/", StringComparison.Ordinal))
            {
                links.AddReference(relative, destination);
            }
        }
        return links;
    }
}
