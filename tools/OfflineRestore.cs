using System.Diagnostics;
using System.Xml.Linq;

namespace RulesMSBuild;

internal static class OfflineRestore
{
    internal static readonly (string Name, string Value)[] OfflineProperties =
    [
        ("NuGetAudit", "false"),
        ("RestoreFallbackFolders", ""),
        ("RestoreAdditionalProjectSources", ""),
        ("RestoreAdditionalProjectFallbackFolders", ""),
    ];

    internal static ProcessStartInfo CreateStartInfo(string sdkRoot, string workingDirectory, bool cppRestorePhase = false)
    {
        var start = new ProcessStartInfo(Path.Combine(sdkRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
        };
        if (cppRestorePhase)
        {
            start.Environment[CppHelperBinding.RestorePhase] = "true";
        }
        IsolatedDotnet.Apply(start.Environment);
        return start;
    }

    internal static Dictionary<string, string> BuildProperties(
        IDictionary<string, string> baseProperties,
        string feed,
        string config,
        string packagesPath)
    {
        var properties = new Dictionary<string, string>(baseProperties, StringComparer.OrdinalIgnoreCase)
        {
            ["RestoreLockedMode"] = "true",
            ["RestorePackagesWithLockFile"] = "true",
            ["RestoreSources"] = feed,
            ["RestoreConfigFile"] = config,
            ["RestorePackagesPath"] = packagesPath,
        };
        foreach (var (name, value) in OfflineProperties)
        {
            properties[name] = value;
        }
        return properties;
    }

    internal static Dictionary<string, string> EntryProperties(
        string root,
        string entry,
        Dictionary<string, string> defaults,
        Dictionary<string, Dictionary<string, string>> entryOverrides,
        string? bundledVersionsProps,
        Func<bool> hasWorkspaceLocks)
    {
        var selected = GraphEntryProperties.For(entry, defaults, entryOverrides);
        selected.Remove("TargetFramework");
        if (bundledVersionsProps is not null)
        {
            selected["NETCoreSdkBundledVersionsProps"] = bundledVersionsProps;
        }
        if (File.Exists(NuGetLocks.ForProject(Path.Combine(root, entry))) ||
            (GraphSolutions.IsSolution(entry) && hasWorkspaceLocks()))
        {
            selected["RestoreLockedMode"] = "true";
        }
        return selected;
    }

    // Keep each root's Restore target, order and properties. A single MSBuild
    // invocation can reuse shared dependency evaluations and target results.
    internal static int Run(ProcessStartInfo start, string config, string feed, string[] roots,
        Func<string, Dictionary<string, string>> properties, bool singleNode, string? option = null, Func<string, string>? helperTarget = null)
    {
        var root = start.WorkingDirectory;
        var scratch = roots.Length > 1 || helperTarget is not null ? Directory.CreateTempSubdirectory("graph-restore-") : null;
        try
        {
            var project = Path.Combine(root, roots[0]);
            if (scratch is not null)
            {
                project = Path.Combine(scratch.FullName, "restore.proj");
                var requests = roots.Select(entry => new XElement("MSBuild",
                    new XAttribute("Projects", Microsoft.Build.Evaluation.ProjectCollection.Escape(Path.Combine(root, entry))),
                    new XAttribute("Targets", helperTarget?.Invoke(entry) ?? "Restore"),
                    new XAttribute("BuildInParallel", "false"),
                    new XAttribute("Properties", string.Join(';', properties(entry)
                        .Select(property => GraphEntryProperties.Assignment(property.Key, property.Value))))));
                new XDocument(new XElement("Project", new XElement("Target", new XAttribute("Name", "Restore"), requests))).Save(project);
            }
            start.ArgumentList.Clear();
            foreach (var argument in new[] { "restore", project, "--configfile", config, "--source", feed, "--packages", Path.Combine(root, ".nuget") })
            {
                start.ArgumentList.Add(argument);
            }
            foreach (var (name, value) in OfflineProperties)
            {
                start.ArgumentList.Add(GraphEntryProperties.Argument(name, value));
            }
            if (singleNode)
            {
                start.ArgumentList.Add("-m:1");
            }
            if (scratch is null)
            {
                foreach (var (key, value) in properties(roots[0]))
                {
                    start.ArgumentList.Add(GraphEntryProperties.Argument(key, value));
                }
            }
            if (option is not null)
            {
                start.ArgumentList.Add(option);
            }
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start Restore");
            child.WaitForExit();
            return child.ExitCode;
        }
        finally
        {
            scratch?.Delete(recursive: true);
        }
    }
}
