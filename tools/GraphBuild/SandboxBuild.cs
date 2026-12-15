namespace RulesMSBuild.GraphBuild;

// Experimental local Build. MSBuild writes to real directories in the disposable
// sandbox. Only the files declared by the Bazel action are read through links.
internal static class SandboxBuild
{
    internal static async Task<int> Run(string[] args)
    {
        var select = args is [_, _, _, _, _, "--select", _, _, ..];
        var firstReference = select ? 8 : 5;
        if (args.Length < firstReference || (args.Length - firstReference) % 2 != 0)
        {
            throw new InvalidDataException("Expected SDK, contract, output, plan, digest and reference path pairs");
        }
        var root = Directory.GetCurrentDirectory();
        var sdk = Path.GetFullPath(args[0]);
        var contract = Path.GetFullPath(args[1]);
        var output = Path.GetFullPath(args[2]);
        var plan = Path.GetFullPath(args[3]);
        var digest = args[4] == "-" ? null : ContractFiles.ReadSdkDigest(args[4]);
        var scratch = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_ROOT", sdk);
            Environment.SetEnvironmentVariable("PATH", sdk + ":/usr/bin:/bin");
            foreach (var key in new[] { "DOTNET_CLI_HOME", "HOME", "TMPDIR" })
            {
                Environment.SetEnvironmentVariable(key, scratch);
            }
            if (select)
            {
                // Share the runner startup with the build. Keep the exact same
                // validated contract as a declared product for graph exports.
                RequireSandbox(root);
                ProjectSelection.Write(args[6], args[7], contract);
            }
            var result = await GraphRunner.Run(["action", root, contract, Path.Combine(scratch, "report.json"), Path.Combine(scratch, "cache"), "Build"],
                GraphRunOptions.Read(), sdkDigest: digest, sandboxReferences: args[firstReference..]);
            if (result == 0)
            {
                GraphPublication.Publish(contract, scratch, output, "Build", false, plan, root);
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

    internal static Dictionary<string, string> Prepare(GraphContract contract, string root, string[] referencePaths, bool restored)
    {
        var execroot = RequireSandbox(root);
        var locked = restored && contract.PackageDigests is { Length: > 0 } && contract.PartitionReferences is not null;
        if ((!contract.BatchRestoreEligible && !locked) || contract.ExternalProjects is null || contract.InputDirectories is { Length: > 0 } ||
            contract.TemporaryDirectories is { Length: > 0 } || contract.SharedInputs.Any(path =>
                path != "global.json" && !(locked && NuGetLocks.IsLockFile(path))))
        {
            throw new InvalidDataException("sandbox_inputs requires a plain synchronized SDK selection");
        }
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        var references = contract.ExternalProjects.Values.SelectMany(project => project.Inputs()).ToHashSet(StringComparer.Ordinal);
        var copies = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new ContractFiles(root, root, links);
        var inputs = contract.SharedInputs.ToHashSet(StringComparer.Ordinal);
        foreach (var (project, declaration) in contract.Projects)
        {
            var folder = Path.GetDirectoryName(project);
            if (string.IsNullOrEmpty(folder) || folder.Contains('/') || folder is "bazel-out" or "external" || folder.StartsWith('.'))
            {
                throw new InvalidDataException("sandbox_inputs requires separate top-level project directories: " + project);
            }
            if (declaration.Configurations is not [var configuration] ||
                declaration.OutputDirectories.Length != 0 || configuration.OutputDirectories.Any(path =>
                    !path.StartsWith(folder + "/bin/", StringComparison.Ordinal) && !path.StartsWith(folder + "/obj/", StringComparison.Ordinal)))
            {
                throw new InvalidDataException("Expected standard bin and obj directories: " + project);
            }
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
            copies.Add(relative, path);
        }
        if (references.Count != 0)
        {
            throw new InvalidDataException("Missing sandbox references");
        }
        foreach (var (relative, source) in copies)
        {
            var destination = files.Resolve(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination);
        }
        return links;
    }
}
