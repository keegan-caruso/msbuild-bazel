using System.Diagnostics;
using System.Text.Json;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Graph;

namespace RulesMSBuild.GraphBuild;

internal sealed record CppCliHelperContract(string Project, string Sha256, string TargetFramework, string RuntimeIdentifier,
    string? AssetsDirectory = null, string[]? ReferenceCaches = null)
{
    internal string Lock => Path.Combine(Path.GetDirectoryName(Project)!, "packages.lock.json").Replace('\\', '/');
    internal string Directory => Path.GetDirectoryName(Project)!.Replace('\\', '/');
    internal string RestoreDirectory => AssetsDirectory ?? Directory + "/obj";
    internal static string StableLock(string native) => NuGetLocks.Named(native).Replace('\\', '/');

    internal string[] RequiredOutputs => CppCliOutputPaths.Outputs(Project, RestoreDirectory);
    internal string[] Outputs => [.. RequiredOutputs, .. ReferenceCaches ?? []];
}

// The native project generates this SDK project and invokes Restore again from
// Build. Both invocations must use the same reviewed helper and locked feed.
internal static class CppCliRestore
{
    private static readonly string[] SourceProperties = ["RestoreSources", "RestoreConfigFile", "RestorePackagesPath",
        "RestoreFallbackFolders", "RestoreAdditionalProjectSources", "RestoreAdditionalProjectFallbackFolders"];

    internal static void ValidateMode(GraphContract contract, string operation, string target, GraphRunOptions options)
    {
        if (contract.CppCliHelpers is not { Count: > 0 })
        {
            return;
        }
        if (operation != "action" || target != "Build" || options.Prepared is not null || options.PartitionAssets is not null ||
            contract.Restore is not null || contract.ExternalProjects is not null || contract.PartitionReferences is not null ||
            contract.StaticGraphRestoreEligible || contract.BatchRestoreEligible)
        {
            throw new InvalidDataException("C++/CLI helpers require a whole graph Build action without prepared or partitioned Restore");
        }
        foreach (var properties in (contract.EntryProperties ?? []).Values.Prepend(contract.Properties))
        {
            if (properties.Keys.Any(key => SourceProperties.Contains(key, StringComparer.OrdinalIgnoreCase)) ||
                properties.Any(pair => (pair.Key.Equals("RestoreLockedMode", StringComparison.OrdinalIgnoreCase) ||
                    pair.Key.Equals("RestorePackagesWithLockFile", StringComparison.OrdinalIgnoreCase)) && pair.Value != "true"))
            {
                throw new InvalidDataException("C++/CLI helper Restore sources and locked mode are controlled by declared archives");
            }
        }
    }

    internal static GraphContract Run(GraphContract contract, string root, string sdk, string config, string feed, bool singleNode)
    {
        if (contract.CppCliHelpers is not { Count: > 0 } && !contract.Projects.Keys.Any(path => Path.GetExtension(path) == ".vcxproj"))
        {
            return contract;
        }
        var files = new ContractFiles(root, sdk);
        var helpers = contract.CppCliHelpers ?? [];
        var locks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (native, helper) in helpers)
        {
            files.Resolve(native);
            files.Resolve(helper.Project);
            files.Resolve(helper.RestoreDirectory);
            CppCliOutputPaths.ValidateAssetsDirectory(helper.Project, helper.RestoreDirectory);
            CppCliOutputPaths.ValidateReferenceCaches(helper.Project, helper.RestoreDirectory, helper.ReferenceCaches ?? []);
            var stable = CppCliHelperContract.StableLock(native);
            if (!contract.Projects.ContainsKey(native) || Path.GetExtension(native) != ".vcxproj" ||
                !helper.Project.Split('/').Contains("obj") ||
                Path.GetFileName(helper.Project) != $"CppClrSupport_{Path.GetFileNameWithoutExtension(native)}.csproj" ||
                helper.Sha256 is not { Length: 64 } || !helper.Sha256.All(char.IsAsciiHexDigit) ||
                string.IsNullOrEmpty(helper.TargetFramework) || string.IsNullOrEmpty(helper.RuntimeIdentifier) ||
                !locks.Add(helper.Lock) || !locks.Add(stable) ||
                !contract.SharedInputs.Contains(stable, StringComparer.Ordinal) || contract.DefinitionDigests?.ContainsKey(stable) != true)
            {
                throw new InvalidDataException("Invalid or conflicting C++/CLI helper contract: " + native);
            }
            var authored = contract.SharedInputs.Concat((contract.DefinitionDigests ?? []).Keys).Concat(contract.Projects.Keys)
                .Concat(contract.Projects.Values.SelectMany(project => project.Inputs.Concat(
                    (project.Configurations ?? []).SelectMany(configuration => configuration.Inputs))));
            if (authored.Any(path => CppCliOutputPaths.Overlaps(helper.RestoreDirectory, path)) ||
                helpers.Any(pair => pair.Key != native && (CppCliOutputPaths.Overlaps(helper.RestoreDirectory, pair.Value.Directory) ||
                    CppCliOutputPaths.Overlaps(helper.RestoreDirectory, pair.Value.RestoreDirectory))))
            {
                throw new InvalidDataException("Overlapping C++/CLI helper assets directory: " + helper.RestoreDirectory);
            }
        }
        using var collection = new ProjectCollection();
        var defaults = new Dictionary<string, string>(contract.Properties, StringComparer.OrdinalIgnoreCase)
        {
            ["NETCoreSdkBundledVersionsProps"] = Path.Combine(sdk, "sdk", contract.SdkVersion, "Microsoft.NETCoreSdk.BundledVersions.props")
        };
        var graph = new ProjectGraph((contract.Entries ?? [contract.Entry]).Select(entry =>
        {
            var properties = GraphEntryProperties.For(entry, defaults, contract.EntryProperties ?? []);
            properties.Remove("TargetFramework");
            return new ProjectGraphEntryPoint(files.Resolve(entry), properties);
        }), collection, null);
        var selected = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var node in graph.ProjectNodes)
        {
            var project = node.ProjectInstance;
            var native = RelativePathComponents.LogicalRelative(root, project.FullPath);
            if (!helpers.TryGetValue(native, out var helper))
            {
                if (Path.GetExtension(native) == ".vcxproj" && project.Targets.ContainsKey("CppCliHelper"))
                {
                    throw new InvalidDataException("Missing C++/CLI helper contract: " + native);
                }
                continue;
            }
            var intermediate = project.GetPropertyValue("IntermediateOutputPath");
            var expected = Path.Combine(Path.GetFullPath(intermediate, Path.GetDirectoryName(project.FullPath)!), "CppCliSupport", Path.GetFileName(helper.Project));
            if (selected.ContainsKey(native) || project.GetPropertyValue("RestoreProjectStyle") != "Unknown" ||
                project.GetPropertyValue("CLRSupport") != "NetCore" || project.GetPropertyValue("ConfigurationType") != "DynamicLibrary" ||
                !project.Targets.ContainsKey("CppCliHelper") || intermediate.Length == 0 ||
                helper.TargetFramework != project.GetPropertyValue("TargetFramework") ||
                helper.RuntimeIdentifier != "win-" + project.GetPropertyValue("Architecture") || files.Resolve(helper.Project) != expected)
            {
                throw new InvalidDataException("C++/CLI helper does not match evaluated project: " + native);
            }
            var properties = project.GlobalProperties.ToDictionary(StringComparer.OrdinalIgnoreCase);
            properties["RestoreLockedMode"] = "true";
            properties["RestorePackagesWithLockFile"] = "true";
            selected.Add(native, properties);
            foreach (var other in graph.ProjectNodes.Where(other => other.ProjectInstance.FullPath != project.FullPath))
            {
                foreach (var name in new[] { "OutputPath", "IntermediateOutputPath" })
                {
                    var value = other.ProjectInstance.GetPropertyValue(name);
                    if (value.Length != 0 && CppCliOutputPaths.Overlaps(helper.RestoreDirectory, RelativePathComponents.LogicalRelative(root,
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(value, Path.GetDirectoryName(other.ProjectInstance.FullPath)!)))))
                    {
                        throw new InvalidDataException("C++/CLI helper assets overlap another project output: " + helper.RestoreDirectory);
                    }
                }
            }
        }
        if (selected.Count != helpers.Count)
        {
            throw new InvalidDataException("C++/CLI helper outside the selected graph");
        }
        if (helpers.Count == 0)
        {
            return contract;
        }
        foreach (var (native, helper) in helpers)
        {
            if (Path.Exists(files.Resolve(helper.RestoreDirectory)))
            {
                throw new InvalidDataException("C++/CLI helper Restore requires absent outputs: " + helper.RestoreDirectory);
            }
            var directory = files.Resolve(helper.Directory);
            if (Path.Exists(directory))
            {
                throw new InvalidDataException("C++/CLI helper Restore requires absent outputs: " + helper.Directory);
            }
            System.IO.Directory.CreateDirectory(directory);
            File.Copy(files.Resolve(CppCliHelperContract.StableLock(native)), files.Resolve(helper.Lock));
        }
        using var timing = GraphProfile.Measure("cppCliRestore");
        var build = new Dictionary<string, string>(contract.Properties, StringComparer.OrdinalIgnoreCase)
        {
            ["RestoreLockedMode"] = "true",
            ["RestorePackagesWithLockFile"] = "true",
            ["RestoreSources"] = feed,
            ["RestoreConfigFile"] = config,
            ["RestorePackagesPath"] = Path.Combine(root, ".nuget"),
            ["RestoreFallbackFolders"] = "",
            ["RestoreAdditionalProjectSources"] = "",
            ["RestoreAdditionalProjectFallbackFolders"] = "",
            ["NuGetAudit"] = "false"
        };
        if (DesktopGraph.Host(contract) is { } host)
        {
            foreach (var (native, properties) in selected)
            {
                foreach (var (key, value) in build)
                {
                    properties.TryAdd(key, value);
                }
                DesktopGraph.Restore(host, files, contract.SdkVersion, native, properties);
            }
        }
        else
        {
            var process = new ProcessStartInfo(Path.Combine(sdk, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
            {
                WorkingDirectory = root,
                UseShellExecute = false
            };
            process.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false";
            process.Environment["MSBUILDUSESERVER"] = "0";
            process.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            if (OfflineRestore.Run(process, config, feed, selected.Keys.ToArray(), entry => selected[entry], singleNode, target: "CppCliHelper") != 0)
            {
                throw new InvalidOperationException("Offline C++/CLI helper Restore failed");
            }
        }
        Verify(contract, files);
        return contract with
        {
            Properties = build
        };
    }

    internal static void Verify(GraphContract contract, ContractFiles files)
    {
        foreach (var (native, helper) in contract.CppCliHelpers ?? [])
        {
            var project = files.Resolve(helper.Project);
            if (!File.Exists(project) || !ContractFiles.Digest(project).Equals(helper.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Generated C++/CLI helper digest mismatch: " + helper.Project);
            }
            if (!File.Exists(files.Resolve(helper.Lock)) || ContractFiles.Digest(files.Resolve(helper.Lock)) !=
                ContractFiles.Digest(files.Resolve(CppCliHelperContract.StableLock(native))))
            {
                throw new InvalidDataException("C++/CLI helper lock changed: " + helper.Lock);
            }
            using var assets = JsonDocument.Parse(File.ReadAllText(files.Resolve(helper.RestoreDirectory + "/project.assets.json")));
            var restore = assets.RootElement.GetProperty("project").GetProperty("restore");
            if (restore.GetProperty("projectPath").GetString() != project ||
                !restore.GetProperty("configFilePaths").EnumerateArray().Select(path => path.GetString())
                    .SequenceEqual([files.Resolve(".package-source/NuGet.Config")]) ||
                !restore.GetProperty("sources").EnumerateObject().Select(source => Path.TrimEndingDirectorySeparator(source.Name))
                    .SequenceEqual([files.Resolve(".package-source")]) ||
                !assets.RootElement.GetProperty("targets").EnumerateObject().Select(target => target.Name).ToHashSet(StringComparer.Ordinal)
                    .SetEquals([helper.TargetFramework, helper.TargetFramework + "/" + helper.RuntimeIdentifier]) ||
                !assets.RootElement.GetProperty("packageFolders").EnumerateObject().Select(folder => Path.TrimEndingDirectorySeparator(folder.Name))
                    .SequenceEqual([Path.Combine(files.Root, ".nuget")]))
            {
                throw new InvalidDataException("Missing or incompatible C++/CLI helper assets: " + helper.Project);
            }
            var outputs = helper.Outputs.ToHashSet(StringComparer.Ordinal);
            foreach (var output in helper.RequiredOutputs)
            {
                if (!File.Exists(files.Resolve(output)))
                {
                    throw new InvalidDataException("Missing C++/CLI helper Restore output: " + output);
                }
            }
            foreach (var directory in new[] { helper.Directory, helper.RestoreDirectory }.Distinct(StringComparer.Ordinal))
            {
                if (!ContainsOnlyHelperOutputs(contract, files, files.Resolve(directory)))
                {
                    throw new InvalidDataException("Undeclared C++/CLI helper Restore output in " + directory);
                }
            }
        }
    }

    internal static bool ContainsOnlyHelperOutputs(GraphContract contract, ContractFiles files, string directory)
    {
        var outputs = (contract.CppCliHelpers ?? []).Values.SelectMany(helper => helper.Outputs).ToHashSet(StringComparer.Ordinal);
        return outputs.Count != 0 && System.IO.Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .All(path => outputs.Contains(RelativePathComponents.LogicalRelative(files.Root, path))) &&
            System.IO.Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories).All(path =>
            {
                files.Resolve(RelativePathComponents.LogicalRelative(files.Root, path));
                return outputs.Any(output => files.Resolve(output).StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal)) ||
                    (contract.CppCliHelpers ?? []).Values.SelectMany(helper => new[] { helper.Directory, helper.RestoreDirectory })
                        .Any(root => path == files.Resolve(root) || path.StartsWith(files.Resolve(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal));
            });
    }
}
