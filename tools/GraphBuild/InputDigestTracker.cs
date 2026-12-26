namespace RulesMSBuild.GraphBuild;

internal sealed class InputDigestTracker
{
    private readonly Dictionary<string, string> inputDigests = new(StringComparer.Ordinal);
    private readonly HashSet<string> readOnlyLinks = new(StringComparer.Ordinal);

    internal InputDigestTracker(ContractFiles files, GraphEvaluationOptions options, IEnumerable<KeyValuePair<string, string>> inputs)
    {
        if (options.CaptureInputDigests)
        {
            foreach (var (relative, physical) in inputs.DistinctBy(pair => pair.Key))
            {
                if (files.IsReadOnlyLink(relative))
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
            if (ContractFiles.InputDigest(currentPaths[relative]) != digest)
            {
                throw new InvalidDataException("Build modified a declared input: " + relative);
            }
        }
    }
}
