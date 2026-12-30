namespace RulesMSBuild.GraphBuild;

internal sealed class InputDigestTracker
{
    private readonly Dictionary<string, string> inputDigests = new(StringComparer.Ordinal);
    private readonly HashSet<string> readOnlyLinks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int>? packageModes;

    internal InputDigestTracker(ContractFiles files, GraphEvaluationOptions options, IEnumerable<KeyValuePair<string, string>> inputs)
    {
        packageModes = options.Prepared?.PackageModes;
        if (options.CaptureInputDigests)
        {
            foreach (var (relative, physical) in inputs.DistinctBy(pair => pair.Key))
            {
                if (packageModes?.ContainsKey(relative) != true && files.IsReadOnlyLink(relative))
                {
                    readOnlyLinks.Add(relative);
                    continue;
                }
                inputDigests[relative] = options.Prepared?.Digests.GetValueOrDefault(relative) ??
                    options.VerifiedDigests?.GetValueOrDefault(relative) ??
                    ContractFiles.InputDigest(physical);
            }
        }
    }

    internal void Verify(ContractFiles files)
    {
        var currentPaths = files.ResolveInputs(inputDigests.Keys.Concat(readOnlyLinks));
        foreach (var relative in readOnlyLinks)
        {
            if (!files.IsReadOnlyLink(relative))
            {
                throw new InvalidDataException("Build modified a declared input: " + relative);
            }
        }
        foreach (var (relative, digest) in inputDigests)
        {
            var path = currentPaths[relative];
            if ((packageModes is not null && packageModes.TryGetValue(relative, out var mode) && ContractFiles.UnixMode(path) != mode) ||
                ContractFiles.InputDigest(path) != digest)
            {
                throw new InvalidDataException("Build modified a declared input: " + relative);
            }
        }
        if (packageModes is not null)
        {
            // A package target can also write a new sibling beside a read-only link.
            var root = files.Resolve(".nuget");
            if (Directory.Exists(root))
            {
                VerifyPackageTree(root, ".nuget");
            }
        }
    }

    private void VerifyPackageTree(string directory, string relative)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var child = relative + "/" + Path.GetFileName(path);
            if (packageModes!.ContainsKey(child))
            {
                continue;
            }
            if (ContractFiles.IsLink(path) || !Directory.Exists(path))
            {
                throw new InvalidDataException("Build modified prepared packages: " + child);
            }
            VerifyPackageTree(path, child);
        }
    }
}
