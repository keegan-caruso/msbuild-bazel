namespace RulesMSBuild.GraphBuild;

// Directory existence can affect Exists() and SDK discovery even without files.
// These declarations guarantee presence, not recursive ownership of contents.
internal static class GraphDirectories
{
    internal static void Prepare(GraphContract contract, ContractFiles files, bool create)
    {
        var paths = contract.InputDirectories ?? [];
        if (paths.Length == 0)
        {
            return;
        }
        contract.RequireVersion(4, "Input directories");
        var resolved = files.ResolveInputs(paths, allowInputLinks: false);
        var outputPaths = contract.Projects.Values
            .SelectMany(project => project.AllOutputDirectories().Concat(project.AllOutputFiles()))
            .ToArray();
        foreach (var relative in paths)
        {
            var path = resolved[relative];
            if (relative.Split('/')[0] is ".nuget" or ".package-source" or ".graph-tools" ||
                outputPaths.Any(output => relative == output || relative.StartsWith(output + "/", StringComparison.Ordinal)))
            {
                throw new InvalidDataException("Input directory overlaps generated state: " + relative);
            }
            if (File.Exists(path))
            {
                throw new InvalidDataException("Expected input directory, found file: " + relative);
            }
        }
        foreach (var relative in paths)
        {
            var path = resolved[relative];
            if (create)
            {
                Directory.CreateDirectory(path);
            }
            else if (!Directory.Exists(path))
            {
                throw new InvalidDataException("Declared input directory is missing: " + relative);
            }
        }
    }
}
