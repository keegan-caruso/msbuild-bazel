using System.Diagnostics;

namespace RulesMSBuild.GraphBuild;

internal enum RestoreMode
{
    StaticGraph,
    Batch,
    Coordinated,
    PerEntry,
}

internal sealed record RestorePlan(RestoreMode Mode, string[] Entries, string? BatchInput = null);

internal static class Restore
{
    internal static RestorePlan ResolvePlan(GraphContract contract, string root)
    {
        var entries = contract.Entries ?? [contract.Entry];
        // Static graph Restore has extra startup cost. Use it only when sync
        // verified a standard SDK graph and this one walk covers a large closure.
        if (contract.StaticGraphRestoreEligible && contract.ExternalProjects is { Count: > 0 } &&
            contract.Projects.Count >= 32 && contract.Entries is { Length: 1 } &&
            !contract.Properties.Keys.Contains("RestoreUseStaticGraphEvaluation", StringComparer.OrdinalIgnoreCase))
        {
            return new RestorePlan(RestoreMode.StaticGraph, entries);
        }
        // NuGet accepts a list of entry projects. Only combine plain selected
        // roots with identical globals and no custom Restore or lock files.
        if (contract.BatchRestoreEligible && contract.ExternalProjects is not null && entries.Length > 1 &&
            contract.EntryProperties is not { Count: > 0 } && !OperatingSystem.IsWindows())
        {
            var paths = entries.Select(entry => Path.Combine(root, entry)).ToArray();
            if (paths.All(path => path.IndexOfAny([';', '"', '%', '$', '@', '*', '?', '\r', '\n']) < 0) &&
                paths.Sum(path => path.Length + 1) < 16000 && !paths.Any(path => File.Exists(NuGetLocks.ForProject(path))))
            {
                return new RestorePlan(RestoreMode.Batch, entries, string.Join(';', paths));
            }
        }
        if (entries.Length > 1 && contract.Restore is not null && contract.ExternalProjects is null)
        {
            // Whole prepared graphs use the same per-root Restore requests as Sync.
            // Keep partitions on their separately qualified NuGet walks.
            return new RestorePlan(RestoreMode.Coordinated, entries);
        }
        return new RestorePlan(RestoreMode.PerEntry, entries);
    }

    internal static GraphContract Run(GraphContract contract, string root, string sdkRoot, bool singleNode)
    {
        if (contract.Properties.Keys.Any(MSBuildPolicy.IsOwnedRestoreProperty))
        {
            throw new InvalidDataException("Graph Restore source, package and fallback paths are controlled by declared archives");
        }
        var packages = Path.Combine(root, ".nuget");
        var source = Path.Combine(root, ".package-source");
        Directory.CreateDirectory(source);
        if (contract.PackageDigests is not null && !Directory.GetFiles(source, "*.nupkg")
            .Select(ContractFiles.Digest).Order(StringComparer.Ordinal).SequenceEqual(contract.PackageDigests.Order(StringComparer.Ordinal)))
        {
            throw new InvalidDataException("Graph package set changed; run your graph-mode sync target before building");
        }
        using var packageSdks = RulesMSBuild.PackageSdks.Prepare(root);
        var config = Path.Combine(source, "NuGet.Config");
        File.WriteAllText(config, MSBuildPolicy.OfflineNuGetConfigXml);
        var plan = ResolvePlan(contract, root);
        Dictionary<string, string> RestoreProperties(string entry)
        {
            var selected = GraphEntryProperties.For(entry, contract.Properties, contract.EntryProperties ?? []);
            selected.Remove("TargetFramework");
            selected["NETCoreSdkBundledVersionsProps"] = MSBuildPolicy.BundledVersionsProps(sdkRoot, contract.SdkVersion);
            if (File.Exists(NuGetLocks.ForProject(Path.Combine(root, entry))) ||
                GraphSolutions.IsSolution(entry) && contract.SharedInputs.Any(NuGetLocks.IsLockFile))
            {
                selected["RestoreLockedMode"] = "true";
            }
            return selected;
        }

        void Invoke(string[] roots, string operation, string? option = null)
        {
            var process = new ProcessStartInfo(Path.Combine(sdkRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
            {
                WorkingDirectory = root,
                UseShellExecute = false,
            };
            if (contract.CppCliHelpers is { Count: > 0 })
            {
                process.Environment[CppHelperBinding.RestorePhase] = "true";
            }
            using var timing = GraphProfile.Measure(operation);
            if (OfflineRestore.Run(process, config, source, roots, RestoreProperties, singleNode, option) != 0)
            {
                throw new InvalidOperationException("Offline graph Restore failed");
            }
        }

        switch (plan.Mode)
        {
            case RestoreMode.StaticGraph:
                Invoke(plan.Entries, "staticGraphRestore", "-p:RestoreUseStaticGraphEvaluation=true");
                break;
            case RestoreMode.Batch:
                Invoke([plan.Entries[0]], "batchRestore", $"-p:RestoreGraphProjectInput=\"{plan.BatchInput}\"");
                break;
            case RestoreMode.Coordinated:
                Invoke(plan.Entries, "coordinatedRestore");
                break;
            case RestoreMode.PerEntry:
                foreach (var entry in plan.Entries)
                {
                    Invoke([entry], "restoreEntry");
                }
                break;
        }
        contract = CppCliRestore.Run(contract, root, sdkRoot, config, source, singleNode);
        var packageFiles = Directory.Exists(packages) ? Directory.GetFiles(packages, "*", SearchOption.AllDirectories)
            .Select(path => RelativePathComponents.LogicalRelative(root, path)) : [];
        return contract with
        {
            SharedInputs = contract.SharedInputs.Concat(packageFiles).ToArray()
        };
    }
}
