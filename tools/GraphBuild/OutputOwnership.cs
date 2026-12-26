namespace RulesMSBuild.GraphBuild;

// One request owns this plan. Paths are validated by ContractFiles before indexing;
// later artifact accesses still resolve paths to catch newly introduced symlinks.
internal sealed class OutputOwnership<TOwner> where TOwner : class
{
    private readonly string root;
    private readonly Dictionary<string, TOwner> directories;
    private readonly Dictionary<string, TOwner> files;
    private readonly string[] inputs;

    internal OutputOwnership(string root, IEnumerable<(TOwner owner, string path)> directories,
        IEnumerable<(TOwner owner, string path)> files, IEnumerable<string> inputs)
    {
        // Keep execution's fail-fast diagnostics and exact-path restrictions.
        this.root = OutputOwnershipIndex<TOwner>.CanonicalPath(root);
        this.inputs = inputs.Select(OutputOwnershipIndex<TOwner>.CanonicalPath).Distinct(OutputOwnershipIndex<TOwner>.PathComparer).Order(OutputOwnershipIndex<TOwner>.PathComparer).ToArray();
        this.directories = BuildSingleOwners(directories, "Overlapping output directories: ");
        this.files = BuildSingleOwners(files, "Overlapping output file ownership: ");
    }

    internal void Validate()
    {
        foreach (var (path, owner) in files)
        {
            if (directories.ContainsKey(path) || Parents(path).Any(parent => files.ContainsKey(parent) ||
                (directories.TryGetValue(parent, out var other) && !ReferenceEquals(owner, other))))
            {
                throw new InvalidDataException("Overlapping output file ownership: " + path);
            }
            if (Array.BinarySearch(inputs, path, OutputOwnershipIndex<TOwner>.PathComparer) >= 0 || ContainsInput(path))
            {
                throw new InvalidDataException("Output file overlaps a declared input: " + path);
            }
        }
        foreach (var (path, owner) in directories)
        {
            foreach (var parent in Parents(path))
            {
                if (files.ContainsKey(parent))
                {
                    throw new InvalidDataException("Overlapping output file ownership: " + parent);
                }
                if (directories.TryGetValue(parent, out var other) && !ReferenceEquals(owner, other))
                {
                    throw new InvalidDataException("Overlapping output directories: " + path);
                }
            }
            if (ContainsInput(path))
            {
                throw new InvalidDataException("Output directory contains a declared input: " + path);
            }
        }
    }

    internal TOwner? Owner(string path)
    {
        var canonical = OutputOwnershipIndex<TOwner>.CanonicalPath(path);
        if (files.TryGetValue(canonical, out var exact))
        {
            return exact;
        }
        foreach (var parent in Parents(canonical))
        {
            if (directories.TryGetValue(parent, out var owner))
            {
                return owner;
            }
        }
        return null;
    }

    private bool ContainsInput(string directory)
    {
        // Descendants form one range beginning at directory + "/".
        // Searching that boundary avoids scanning every input for each output.
        var prefix = directory + "/";
        var index = Array.BinarySearch(inputs, prefix, OutputOwnershipIndex<TOwner>.PathComparer);
        if (index < 0)
        {
            index = ~index;
        }
        return index < inputs.Length && inputs[index].StartsWith(prefix, OutputOwnershipIndex<TOwner>.PathComparison);
    }

    private IEnumerable<string> Parents(string path) => OutputOwnershipIndex<TOwner>.Parents(path, root);

    private static Dictionary<string, TOwner> BuildSingleOwners(IEnumerable<(TOwner owner, string path)> entries, string message)
    {
        var map = new Dictionary<string, TOwner>(OutputOwnershipIndex<TOwner>.PathComparer);
        foreach (var (owner, rawPath) in entries)
        {
            var path = OutputOwnershipIndex<TOwner>.CanonicalPath(rawPath);
            if (map.TryGetValue(path, out var existing))
            {
                if (!ReferenceEquals(existing, owner))
                {
                    throw new InvalidDataException(message + path);
                }
            }
            else
            {
                map.Add(path, owner);
            }
        }
        return map;
    }
}
