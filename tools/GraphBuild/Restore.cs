using System.Diagnostics;

namespace RulesMSBuild.GraphBuild;

internal static class Restore
{
    internal static GraphContract Run(GraphContract contract, string root, string sdkRoot, bool singleNode)
    {
        var owned = new[] { "NetCoreSdkRoot", "NETCoreSdkBundledVersionsProps", "DOTNET_HOST_PATH", "RestoreSources", "RestoreConfigFile", "RestorePackagesPath", "RestoreFallbackFolders", "RestoreAdditionalProjectSources", "RestoreAdditionalProjectFallbackFolders" };
        if (contract.Properties.Keys.Any(key => owned.Contains(key, StringComparer.OrdinalIgnoreCase)))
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
        File.WriteAllText(config, "<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>");
        // Static graph Restore has extra startup cost. Use it only when sync
        // verified a standard SDK graph and this one walk covers a large closure.
        var staticGraph = contract.StaticGraphRestoreEligible && contract.ExternalProjects is { Count: > 0 } &&
            contract.Projects.Count >= 32 && contract.Entries is { Length: 1 } &&
            !contract.Properties.Keys.Contains("RestoreUseStaticGraphEvaluation", StringComparer.OrdinalIgnoreCase);
        var entries = contract.Entries ?? [contract.Entry];
        // NuGet accepts a list of entry projects. Only combine plain selected
        // roots with identical globals and no custom Restore or lock files.
        string? batch = null;
        if (contract.BatchRestoreEligible && contract.ExternalProjects is not null && entries.Length > 1 &&
            contract.EntryProperties is not { Count: > 0 } && !OperatingSystem.IsWindows())
        {
            var paths = entries.Select(entry => Path.Combine(root, entry)).ToArray();
            if (paths.All(path => path.IndexOfAny([';', '"', '%', '$', '@', '*', '?', '\r', '\n']) < 0) &&
                paths.Sum(path => path.Length + 1) < 16000 && !paths.Any(path => File.Exists(NuGetLocks.ForProject(path))))
            {
                batch = string.Join(';', paths);
            }
        }
        foreach (var entry in batch is null ? entries : [entries[0]])
        {
            var process = new ProcessStartInfo(Path.Combine(sdkRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
            {
                WorkingDirectory = root,
                UseShellExecute = false,
            };
            foreach (var argument in new[] { "restore", Path.Combine(root, entry), "--configfile", config, "--source", source, "--packages", packages, "-p:NuGetAudit=false",
                "-p:RestoreFallbackFolders=", "-p:RestoreAdditionalProjectSources=", "-p:RestoreAdditionalProjectFallbackFolders=" })
            {
                process.ArgumentList.Add(argument);
            }
            process.ArgumentList.Add(GraphEntryProperties.Argument("NETCoreSdkBundledVersionsProps", Path.Combine(sdkRoot, "sdk", contract.SdkVersion, "Microsoft.NETCoreSdk.BundledVersions.props")));
            // Restore each project's authored frameworks; the build graph still selects its requested framework.
            foreach (var (key, value) in GraphEntryProperties.For(entry, contract.Properties, contract.EntryProperties ?? []).Where(property => !property.Key.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase)))
            {
                process.ArgumentList.Add(GraphEntryProperties.Argument(key, value));
            }
            if (File.Exists(NuGetLocks.ForProject(Path.Combine(root, entry))) ||
                GraphSolutions.IsSolution(entry) && contract.SharedInputs.Any(NuGetLocks.IsLockFile))
            {
                process.ArgumentList.Add("-p:RestoreLockedMode=true");
            }
            if (singleNode)
            {
                process.ArgumentList.Add("-m:1");
            }
            if (staticGraph)
            {
                process.ArgumentList.Add("-p:RestoreUseStaticGraphEvaluation=true");
            }
            if (batch is not null)
            {
                process.ArgumentList.Add($"-p:RestoreGraphProjectInput=\"{batch}\"");
            }
            using var timing = GraphProfile.Measure(batch is not null ? "batchRestore" : staticGraph ? "staticGraphRestore" : "restoreEntry");
            using var child = Process.Start(process) ?? throw new InvalidOperationException("Could not start Restore");
            child.WaitForExit();
            if (child.ExitCode != 0)
            {
                throw new InvalidOperationException("Offline graph Restore failed");
            }
        }
        var packageFiles = Directory.Exists(packages) ? Directory.GetFiles(packages, "*", SearchOption.AllDirectories)
            .Select(path => RelativePathComponents.LogicalRelative(root, path)) : [];
        return contract with
        {
            SharedInputs = contract.SharedInputs.Concat(packageFiles).ToArray()
        };
    }
}
