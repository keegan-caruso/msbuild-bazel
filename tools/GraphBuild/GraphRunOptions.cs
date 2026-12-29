namespace RulesMSBuild.GraphBuild;

internal sealed record GraphRunOptions(string? Prepared, bool ReadOnlyPackages, bool DebugBinlog,
    bool SingleNode, string? DebugSourceRoot, string? PartitionAssets, bool ScopedRestore, bool TrustedSdk)
{
    internal static GraphRunOptions TakeFromEnvironment()
    {
        string? Take(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
            return string.IsNullOrEmpty(value) ? null : value;
        }
        return new GraphRunOptions(
            Take("RULES_MSBUILD_GRAPH_PREPARED_RESTORE"),
            Take("RULES_MSBUILD_GRAPH_READONLY_PACKAGES") == "1", Take("RULES_MSBUILD_GRAPH_BINLOG") == "1",
            Take("RULES_MSBUILD_GRAPH_SINGLE_NODE") == "1", Take("RULES_MSBUILD_GRAPH_DEBUG_SOURCE_ROOT"), Take("RULES_MSBUILD_PARTITION_ASSETS"),
            Take("RULES_MSBUILD_SCOPED_RESTORE") == "1", Take("RULES_MSBUILD_GRAPH_TRUSTED_SDK") == "1");
    }
}
