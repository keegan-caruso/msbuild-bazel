namespace RulesMSBuild.GraphBuild;

// Retain the logical contract paths for output verification and publication.
// Only declared generated inputs may redirect to a file in bazel-out.
internal sealed class SandboxInputs(string[] pairs) : Dictionary<string, string>(StringComparer.Ordinal)
{
    internal string[] Pairs => pairs;
    internal Dictionary<string, string> References { get; } = new(StringComparer.Ordinal);
}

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

    private static string RequireSandbox(string root)
    {
        // A standalone action can see a symlink forest pointing into the checkout.
        // Refuse to run there, even if the selected projects look writable.
        var workspace = new DirectoryInfo(root);
        var action = workspace.Parent?.Parent;
        var sandbox = action?.Parent?.Parent;
        if (OperatingSystem.IsWindows() || workspace.Parent?.Name != "execroot" ||
            !int.TryParse(action?.Name, out _) || action.Parent?.Name is not ("processwrapper-sandbox" or "darwin-sandbox" or "linux-sandbox") ||
            sandbox?.Name != "sandbox" || sandbox.Parent is null)
        {
            throw new InvalidDataException("sandbox_inputs requires a local Bazel sandbox under the default output base");
        }
        return Path.Combine(sandbox.Parent.FullName, "execroot", workspace.Name);
    }

    internal static Dictionary<string, string> Prepare(GraphContract contract, string root, SandboxInputs links, bool restored)
    {
        var execroot = RequireSandbox(root);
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
        var files = new ContractFiles(root, root, links);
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
        foreach (var relative in inputs)
        {
            if (!RelativePathComponents.IsSafeRelative(relative) || relative.StartsWith("bazel-out/", StringComparison.Ordinal) ||
                relative.StartsWith("external/", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Unsafe sandbox input: " + relative);
            }
            var target = Path.Combine(execroot, relative);
            // Top-level files in the outer execroot are themselves forest links.
            if (!File.Exists(target) || relative.Contains('/') && new FileInfo(target).LinkTarget is not null)
            {
                throw new InvalidDataException("Expected a regular sandbox source: " + relative);
            }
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
                var target = Path.Combine(execroot, path);
                if (!File.Exists(target) || new FileInfo(target).LinkTarget is not null)
                {
                    throw new InvalidDataException("Expected a regular sandbox reference: " + relative);
                }
                links.Add(relative, target);
                links.References.Add(relative, Path.Combine(root, path));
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
