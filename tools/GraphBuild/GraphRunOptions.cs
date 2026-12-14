namespace RulesMSBuild.GraphBuild;

internal sealed record GraphRunOptions(string? RemoteUrl, string? BearerToken, string? LocalState,
    string? Prepared, bool ReadOnlyPackages, bool Profile, bool EvaluationProfile, string CopyMode, bool RemoteReadOnly, bool ReuseBuildCache = false, bool SingleNode = false, string? DebugSourceRoot = null, string? PartitionAssets = null)
{
    internal static GraphRunOptions Read()
    {
        string? Take(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
            return string.IsNullOrEmpty(value) ? null : value;
        }
        var result = new GraphRunOptions(Take("RULES_MSBUILD_PROJECT_CACHE_URL"), Take("RULES_MSBUILD_PROJECT_CACHE_BEARER_TOKEN"),
            Take("RULES_MSBUILD_GRAPH_LOCAL_STATE"), Take("RULES_MSBUILD_GRAPH_PREPARED_RESTORE"),
            Take("RULES_MSBUILD_GRAPH_READONLY_PACKAGES") == "1", Take("RULES_MSBUILD_GRAPH_PROFILE") == "1",
            Take("RULES_MSBUILD_GRAPH_EVALUATION_PROFILE") == "1", Take("RULES_MSBUILD_GRAPH_COPY_MODE") ?? "clone",
            RulesMSBuild.ProjectCache.ProjectCachePolicy.ReadOnly(Take("RULES_MSBUILD_PROJECT_CACHE_READ_ONLY")),
            Take("RULES_MSBUILD_GRAPH_REUSE_BUILD_CACHE") == "1", Take("RULES_MSBUILD_GRAPH_SINGLE_NODE") == "1", Take("RULES_MSBUILD_GRAPH_DEBUG_SOURCE_ROOT"), Take("RULES_MSBUILD_PARTITION_ASSETS"));
        if (result.CopyMode is not ("copy" or "clone"))
        {
            throw new InvalidDataException("RULES_MSBUILD_GRAPH_COPY_MODE must be copy or clone");
        }
        return result;
    }
}
