namespace RulesMSBuild.GraphBuild;

// Local Build. MSBuild writes to real directories in the disposable
// sandbox. Only the files declared by the Bazel action are read through links.
internal static class SandboxBuild
{
    internal static int Run(string[] args)
    {
        const int firstReference = 4;
        if (args.Length < firstReference || (args.Length - firstReference) % 2 != 0)
        {
            throw new InvalidDataException("Expected SDK, contract, output, plan and reference path pairs");
        }
        var root = Directory.GetCurrentDirectory();
        var sdk = Path.GetFullPath(args[0]);
        var contract = Path.GetFullPath(args[1]);
        var output = Path.GetFullPath(args[2]);
        var plan = Path.GetFullPath(args[3]);
        var scratch = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_ROOT", sdk);
            Environment.SetEnvironmentVariable("PATH", sdk + ":/usr/bin:/bin");
            foreach (var key in new[] { "DOTNET_CLI_HOME", "HOME", "TMPDIR" })
            {
                Environment.SetEnvironmentVariable(key, scratch);
            }
            var inputs = new SandboxInputs(args[firstReference..]);
            var result = GraphRunner.Run(["action", root, contract, Path.Combine(scratch, "report.json"), "Build"],
                GraphRunOptions.Read(), sandboxReferences: inputs);
            if (result == 0)
            {
                GraphPublication.Publish(contract, scratch, output, "Build", false, plan, root, inputs);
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

    private static void RequireRealParents(string root, string relative, string diagnosticPath)
    {
        var full = Path.GetFullPath(relative, root);
        for (var current = Path.GetDirectoryName(full)!; current != root; current = Path.GetDirectoryName(current)!)
        {
            if (new FileInfo(current).LinkTarget is not null || new DirectoryInfo(current).LinkTarget is not null)
            {
                throw new InvalidDataException("Symlinks are not supported in graph contracts: " + diagnosticPath);
            }
        }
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

    internal static Dictionary<string, string> Prepare(GraphContract contract, string root, SandboxInputs links, bool restored)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        RequireSandbox(normalizedRoot);
        var locked = restored && contract.PackageDigests is { Length: > 0 } && contract.PartitionReferences is not null;
        if ((!contract.BatchRestoreEligible && !locked) || contract.ExternalProjects is null || contract.InputDirectories is { Length: > 0 } ||
            contract.TemporaryDirectories is { Length: > 0 } || contract.SharedInputs.Any(path =>
                path != "global.json" && !(locked && NuGetLocks.IsLockFile(path))))
        {
            throw new InvalidDataException("sandbox_inputs requires a plain synchronized SDK selection");
        }
        var referencePaths = links.Pairs;
        // SDK probing of implementation assemblies still requires adjacent DLLs.
        var direct = restored && contract.PartitionReferences is not null &&
            contract.ExternalProjects.Values.All(binding => !binding.ResolveDependencies || binding.ReferenceOnly);
        var references = contract.ExternalProjects.Values.SelectMany(project => project.Inputs()).ToHashSet(StringComparer.Ordinal);
        var copies = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new ContractFiles(normalizedRoot, normalizedRoot, links);
        var inputs = contract.SharedInputs.ToHashSet(StringComparer.Ordinal);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (project, declaration) in contract.Projects)
        {
            if (declaration.Configurations is not [var configuration] || declaration.OutputDirectories.Length != 0 ||
                !GraphProjectKind.HasSandboxLayout(project, configuration.OutputDirectories, folders))
            {
                throw new InvalidDataException("sandbox_inputs requires separate top-level projects with standard bin and obj directories: " + project);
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
        foreach (var relative in inputs)
        {
            if (!RelativePathComponents.IsSafeRelative(relative) || relative.StartsWith("bazel-out/", StringComparison.Ordinal) ||
                relative.StartsWith("external/", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Unsafe sandbox input: " + relative);
            }
            RequireRealParents(normalizedRoot, relative, relative);
            var target = ResolveSandboxLink(normalizedRoot, Path.Combine(normalizedRoot, relative), relative, relative, sourceInput: true, ref outerRoot);
            links.Add(relative, target);
        }
        files.ResolveInputs(links.Keys);
        for (var i = 0; i < referencePaths.Length; i += 2)
        {
            var path = referencePaths[i];
            var relative = referencePaths[i + 1];
            if (!references.Remove(relative) || !path.StartsWith("bazel-out/", StringComparison.Ordinal) ||
                !RelativePathComponents.IsSafeRelative(path))
            {
                throw new InvalidDataException("Unexpected sandbox reference: " + relative);
            }
            if (direct)
            {
                RequireRealParents(normalizedRoot, path, relative);
                var linkPath = Path.Combine(normalizedRoot, path);
                var target = ResolveSandboxLink(normalizedRoot, linkPath, relative, path, sourceInput: false, ref outerRoot);
                links.Add(relative, target);
                links.References.Add(relative, linkPath);
            }
            else
            {
                copies.Add(relative, path);
            }
        }
        if (references.Count != 0)
        {
            throw new InvalidDataException("Missing sandbox references");
        }
        files.ResolveInputs(links.References.Keys);
        foreach (var (relative, source) in copies)
        {
            var destination = files.Resolve(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination);
        }
        return links;
    }
}
