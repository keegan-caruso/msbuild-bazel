using System.Text.Json;
using System.Xml;

namespace RulesMSBuild.GraphBuild;

internal sealed record GraphRunOptions(string? Prepared, bool DebugBinlog,
    bool SingleNode, string? DebugSourceRoot, string? PartitionAssets, bool ScopedRestore, bool TrustedSdk,
    bool ManagedSdk, bool RequirePortableRestore, string[] Args)
{
    internal TargetAppHost? AppHost
    {
        get; init;
    }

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
            Take("RULES_MSBUILD_GRAPH_BINLOG") == "1",
            Take("RULES_MSBUILD_GRAPH_SINGLE_NODE") == "1", Take("RULES_MSBUILD_GRAPH_DEBUG_SOURCE_ROOT"), Take("RULES_MSBUILD_PARTITION_ASSETS"),
            Take("RULES_MSBUILD_SCOPED_RESTORE") == "1", Take("RULES_MSBUILD_GRAPH_TRUSTED_SDK") == "1",
            Take("RULES_MSBUILD_GRAPH_MANAGED_SDK") == "1", Take("RULES_MSBUILD_GRAPH_REQUIRE_RESTORE") == "1",
            Take("RULES_MSBUILD_GRAPH_ARGS") is { } args
                ? JsonSerializer.Deserialize<string[]>(args) ?? throw new InvalidDataException("Expected a graph argument array")
                : [])
        {
            AppHost = Take("RULES_MSBUILD_GRAPH_APPHOST") is { } host ? TargetAppHost.Parse(host) : null
        };
    }

    // Restore and evaluation share these globals. Keep the selected roots, tool
    // bindings, property-based configuration selectors and output paths fixed.
    internal GraphContract ApplyArguments(GraphContract contract)
    {
        if (Args.Length == 0)
        {
            return contract;
        }

        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "TargetFramework", "TargetFrameworks", "DesignTimeBuild", "SkipCompilerExecution",
            "ProvideCommandLineArgs", "BuildProjectReferences", "DeterministicSourcePaths", "DeterministicTimestamp",
            "BaseIntermediateOutputPath", "IntermediateOutputPath", "BaseOutputPath", "OutputPath", "OutDir",
            "PublishDir", "PackageOutputPath", "ProjectAssetsFile", "NUGET_PACKAGES", "DOTNET_ROOT", "DOTNET_CLI_HOME",
        };
        owned.UnionWith(OfflineRestore.OfflineProperties.Select(pair => pair.Name));
        owned.UnionWith(IsolatedDotnet.Canonical.Select(pair => pair.Name));
        owned.UnionWith(contract.Properties.Keys);
        owned.UnionWith((contract.ToolProperties ?? []).Keys);
        owned.UnionWith((contract.EntryProperties ?? []).Values.SelectMany(values => values.Keys));
        owned.UnionWith(contract.Projects.Values.SelectMany(project => project.Configurations ?? [])
            .SelectMany(configuration => configuration.Properties.Keys));

        var properties = new Dictionary<string, string>(contract.Properties, StringComparer.OrdinalIgnoreCase);
        foreach (var arg in Args)
        {
            var separator = arg?.IndexOf('=') ?? -1;
            var prefix = arg?.IndexOf(':') ?? -1;
            if (arg is null || prefix < 2 || arg[0] is not ('-' or '/') ||
                arg[1..prefix].ToUpperInvariant() is not ("P" or "PROPERTY") ||
                separator <= prefix + 1 || arg.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                throw new InvalidDataException("Unsupported graph argument. Expected -p:Name=value or -property:Name=value");
            }
            var name = arg[(prefix + 1)..separator];
            try
            {
                XmlConvert.VerifyNCName(name);
            }
            catch (XmlException e)
            {
                throw new InvalidDataException("Invalid graph property name: " + name, e);
            }
            if (MSBuildPolicy.IsReservedGraphProperty(name) || owned.Contains(name) ||
                name.StartsWith("RULES_MSBUILD_", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Reserved or conflicting graph property: " + name);
            }
            properties[name] = arg[(separator + 1)..];
        }
        return contract with
        {
            Properties = properties
        };
    }
}
