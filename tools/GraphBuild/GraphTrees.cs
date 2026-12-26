namespace RulesMSBuild.GraphBuild;

// Tree membership is a reviewed sync contract. Bytes participate in SharedInputs;
// newly added files must not silently bypass project-cache fingerprints.
internal static class GraphTrees
{
    internal static void Verify(GraphContract contract, ContractFiles files)
    {
        if (contract.InputTrees?.Count is not > 0)
        {
            return;
        }
        contract.RequireVersion(12, "Input trees");
        var shared = contract.SharedInputs.ToHashSet(StringComparer.Ordinal);
        foreach (var (root, tree) in contract.InputTrees)
        {
            var directory = files.Resolve(root);
            var expectedFiles = tree.Files.ToHashSet(StringComparer.Ordinal);
            var expectedDirectories = tree.Directories.ToHashSet(StringComparer.Ordinal);
            if (!Directory.Exists(directory) ||
                expectedFiles.Count != tree.Files.Length ||
                expectedDirectories.Count != tree.Directories.Length ||
                expectedFiles.Overlaps(expectedDirectories) ||
                expectedFiles.Any(path => !path.StartsWith(root + "/", StringComparison.Ordinal) || !shared.Contains(path)) ||
                expectedDirectories.Any(path => !path.StartsWith(root + "/", StringComparison.Ordinal)))
            {
                throw new InvalidDataException("Input tree requires declared members: " + root);
            }
            var actualFiles = new HashSet<string>(StringComparer.Ordinal);
            var actualDirectories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (path, isDirectory) in NoLinkTree.Entries(directory, "Input tree symlinks are unsupported: "))
            {
                var logical = root + "/" + RelativePathComponents.LogicalRelative(directory, path);
                (isDirectory ? actualDirectories : actualFiles).Add(logical);
            }
            if (!actualFiles.SetEquals(expectedFiles) || !actualDirectories.SetEquals(expectedDirectories))
            {
                throw new InvalidDataException("Input tree membership changed; rerun sync: " + root);
            }
        }
    }
}
