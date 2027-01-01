using System.Text.Json;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

namespace RulesMSBuild.GraphBuild;

// The native project generates this SDK project and invokes Restore again from
// Build. Both invocations must use the same reviewed helper and locked feed.
internal static class CppCliRestore
{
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
            if (properties.Keys.Any(MSBuildPolicy.IsRestoreSourceProperty) ||
                properties.Any(pair => (pair.Key.Equals("RestoreLockedMode", StringComparison.OrdinalIgnoreCase) ||
                    pair.Key.Equals("RestorePackagesWithLockFile", StringComparison.OrdinalIgnoreCase)) && pair.Value != "true"))
            {
                throw new InvalidDataException("C++/CLI helper Restore sources and locked mode are controlled by declared archives");
            }
        }
    }

    internal static GraphContract Run(
        GraphContract contract,
        string root,
        string sdk,
        string config,
        string feed,
        bool singleNode,
        IDictionary<string, string>? verifiedDigests = null)
    {
        if (contract.CppCliHelpers is not { Count: > 0 } helpers)
        {
            return contract;
        }
        var files = new ContractFiles(root, sdk);
        var locks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var authored = contract.SharedInputs.Concat((contract.DefinitionDigests ?? []).Keys).Concat(contract.Projects.Keys)
            .Concat(contract.Projects.Values.SelectMany(project => project.AllInputs()))
            .ToArray();
        foreach (var (native, helper) in helpers)
        {
            files.Resolve(native);
            files.Resolve(helper.Project);
            CppCliOutputPaths.ValidateContract(native, helper.Project, helper.Sha256, helper.TargetFramework, helper.RuntimeIdentifier, "Invalid or conflicting C++/CLI helper contract: ");
            files.Resolve(helper.RestoreDirectory);
            CppCliOutputPaths.ValidateAssetsDirectory(helper.Project, helper.RestoreDirectory);
            CppCliOutputPaths.ValidateReferenceCaches(helper.Project, helper.RestoreDirectory, helper.ReferenceCaches ?? []);
            var stable = CppCliHelperContract.StableLock(native);
            if (!contract.Projects.ContainsKey(native) ||
                !locks.Add(helper.Lock) || !locks.Add(stable) ||
                !contract.SharedInputs.Contains(stable, StringComparer.Ordinal) || contract.DefinitionDigests?.ContainsKey(stable) != true)
            {
                throw new InvalidDataException("Invalid or conflicting C++/CLI helper contract: " + native);
            }
            if (authored.Any(path => CppCliOutputPaths.Overlaps(helper.RestoreDirectory, path)) ||
                helpers.Any(pair => pair.Key != native && (CppCliOutputPaths.Overlaps(helper.RestoreDirectory, pair.Value.Directory) ||
                    CppCliOutputPaths.Overlaps(helper.RestoreDirectory, pair.Value.RestoreDirectory))))
            {
                throw new InvalidDataException("Overlapping C++/CLI helper assets directory: " + helper.RestoreDirectory);
            }
        }
        using var collection = new ProjectCollection();
        var evaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);
        var defaults = new Dictionary<string, string>(contract.Properties, StringComparer.OrdinalIgnoreCase)
        {
            ["NETCoreSdkBundledVersionsProps"] = MSBuildPolicy.BundledVersionsProps(sdk, contract.SdkVersion)
        };
        var graph = new ProjectGraph((contract.Entries ?? [contract.Entry]).Select(entry =>
        {
            var properties = GraphEntryProperties.For(entry, defaults, contract.EntryProperties ?? []);
            properties.Remove("TargetFramework");
            return new ProjectGraphEntryPoint(files.Resolve(entry), properties);
        }), collection, (path, globals, projects) => ProjectInstance.FromFile(path, new ProjectOptions
        {
            GlobalProperties = globals,
            ProjectCollection = projects,
            LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
            EvaluationContext = evaluationContext
        }));
        var selected = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var node in graph.ProjectNodes)
        {
            var project = node.ProjectInstance;
            var native = RelativePathComponents.LogicalRelative(root, project.FullPath);
            if (!helpers.TryGetValue(native, out var helper))
            {
                if (CppHelperBinding.IsNativeProject(native) && CppHelperBinding.HasHelperTarget(project))
                {
                    throw new InvalidDataException("Missing C++/CLI helper contract: " + native);
                }
                continue;
            }
            CppHelperBinding.ValidateNode(root, project, helper.Project, helper.TargetFramework, helper.RuntimeIdentifier);
            if (selected.ContainsKey(native))
            {
                throw new InvalidDataException("Ambiguous C++/CLI helper owner: " + native);
            }
            var properties = project.GlobalProperties.ToDictionary(StringComparer.OrdinalIgnoreCase);
            properties["RestoreLockedMode"] = "true";
            properties["RestorePackagesWithLockFile"] = "true";
            selected.Add(native, properties);
            foreach (var other in graph.ProjectNodes.Where(other => !RelativePathComponents.NativeComparer.Equals(other.ProjectInstance.FullPath, project.FullPath)))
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
        var build = OfflineRestore.BuildProperties(contract.Properties, feed, config, Path.Combine(root, ".nuget"));
        string HelperTarget(string entry) => CppHelperBinding.Target(entry, helpers[entry].Project);
        if (contract.ExecutionEngine == GraphEngine.DesktopGraphHost)
        {
            var host = DesktopGraph.Host(contract);
            foreach (var (native, properties) in selected)
            {
                foreach (var (key, value) in build)
                {
                    properties[key] = value;
                }
                DesktopGraph.Restore(host, files, contract.SdkVersion, native, properties, HelperTarget(native));
            }
        }
        else
        {
            var process = OfflineRestore.CreateStartInfo(sdk, root, cppRestorePhase: true);
            if (OfflineRestore.Run(process, config, feed, selected.Keys.ToArray(), entry => selected[entry], singleNode, helperTarget: HelperTarget) != 0)
            {
                throw new InvalidOperationException("Offline C++/CLI helper Restore failed");
            }
        }
        Verify(contract, files, verifiedDigests);
        return contract with
        {
            Properties = build
        };
    }

    internal static void Verify(GraphContract contract, ContractFiles files, IDictionary<string, string>? verifiedDigests = null)
    {
        foreach (var (native, helper) in contract.CppCliHelpers ?? [])
        {
            var project = files.Resolve(helper.Project);
            var projectDigest = CppCliOutputPaths.VerifyHelperDigest(project, helper.Sha256, helper.Project);
            if (verifiedDigests is not null)
            {
                verifiedDigests[helper.Project] = ContractFiles.InputDigest(project, projectDigest);
            }
            var lockPath = files.Resolve(helper.Lock);
            var stableLockPath = files.Resolve(CppCliHelperContract.StableLock(native));
            if (!File.Exists(lockPath))
            {
                throw new InvalidDataException("C++/CLI helper lock changed: " + helper.Lock);
            }
            var lockDigest = ContractFiles.Digest(lockPath);
            if (lockDigest != ContractFiles.Digest(stableLockPath))
            {
                throw new InvalidDataException("C++/CLI helper lock changed: " + helper.Lock);
            }
            if (verifiedDigests is not null)
            {
                verifiedDigests[helper.Lock] = ContractFiles.InputDigest(lockPath, lockDigest);
            }
            using var assets = JsonDocument.Parse(File.ReadAllText(files.Resolve(helper.RestoreDirectory + "/project.assets.json")));
            var restore = assets.RootElement.GetProperty("project").GetProperty("restore");
            if (!RelativePathComponents.NativeComparer.Equals(restore.GetProperty("projectPath").GetString(), project) ||
                !restore.GetProperty("configFilePaths").EnumerateArray().Select(path => path.GetString())
                    .SequenceEqual([files.Resolve(".package-source/NuGet.Config")], RelativePathComponents.NativeComparer) ||
                !restore.GetProperty("sources").EnumerateObject().Select(source => Path.TrimEndingDirectorySeparator(source.Name))
                    .SequenceEqual([files.Resolve(".package-source")], RelativePathComponents.NativeComparer) ||
                !CppCliOutputPaths.HasExpectedTargets(
                    assets.RootElement.GetProperty("targets").EnumerateObject().Select(target => target.Name),
                    helper.TargetFramework,
                    helper.RuntimeIdentifier) ||
                !assets.RootElement.GetProperty("packageFolders").EnumerateObject().Select(folder => Path.TrimEndingDirectorySeparator(folder.Name))
                    .SequenceEqual([Path.Combine(files.Root, ".nuget")], RelativePathComponents.NativeComparer))
            {
                throw new InvalidDataException("Missing or incompatible C++/CLI helper assets: " + helper.Project);
            }
            CppCliOutputPaths.VerifyRequiredOutputs(helper.RequiredOutputs, files.Resolve);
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
        if (contract.CppCliHelpers is not { Count: > 0 } helpers)
        {
            return false;
        }
        var outputRelatives = helpers.Values.SelectMany(helper => helper.Outputs).ToHashSet(RelativePathComponents.NativeComparer);
        if (outputRelatives.Count == 0)
        {
            return false;
        }
        var roots = helpers.Values.SelectMany(helper => new[] { helper.Directory, helper.RestoreDirectory }).ToArray();
        try
        {
            foreach (var (path, isDirectory) in NoLinkTree.Entries(directory, "Linked C++/CLI helper Restore output: "))
            {
                var relative = RelativePathComponents.LogicalRelative(files.Root, path);
                if (!isDirectory)
                {
                    if (!outputRelatives.Contains(relative))
                    {
                        return false;
                    }
                    continue;
                }
                var prefix = relative + "/";
                if (!outputRelatives.Any(output => output.StartsWith(prefix, RelativePathComponents.NativeComparison)) &&
                    !roots.Any(root => RelativePathComponents.NativeComparer.Equals(relative, root) || relative.StartsWith(root + "/", RelativePathComponents.NativeComparison)))
                {
                    return false;
                }
            }
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
