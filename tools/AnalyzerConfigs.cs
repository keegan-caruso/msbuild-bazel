using System;
using System.IO;
using System.Linq;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;

namespace RulesMSBuild;

// SDK discovery walks to the filesystem root, including Bazel's input/output
// ancestors. Only that automatic discovery is bounded; authored reads still fail
// normal input validation when they leave the declared workspace.
internal static class AnalyzerConfigs
{
    internal static bool IsAmbient(ProjectItem item, string root, string sdkRoot)
    {
        if (item.ItemType is not ("EditorConfigFiles" or "GlobalAnalyzerConfigFiles"))
        {
            return false;
        }
        return IsAmbient(item.Xml.ContainingProject.FullPath, item.GetMetadataValue("FullPath"), root, sdkRoot);
    }

    private static bool IsAmbient(string document, string path, string root, string sdkRoot)
    {
        static string Prefix(string directory) =>
            directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        var sdkPrefix = Prefix(sdkRoot);
        if (!document.StartsWith(sdkPrefix, StringComparison.Ordinal) ||
            Path.GetFileName(document) != "Microsoft.Managed.Core.targets")
        {
            return false;
        }
        return path.Length != 0 && !path.StartsWith(Prefix(root), StringComparison.Ordinal) &&
            !path.StartsWith(sdkPrefix, StringComparison.Ordinal);
    }

    internal static void Bound(ProjectInstance instance, string root, string sdkRoot)
    {
        foreach (var kind in new[] { "EditorConfigFiles", "GlobalAnalyzerConfigFiles" })
        {
            foreach (var item in instance.GetItems(kind).ToArray())
            {
                if (IsAmbient(item.GetMetadataValue("DefiningProjectFullPath"), item.GetMetadataValue("FullPath"), root, sdkRoot))
                {
                    instance.RemoveItem(item);
                }
            }
        }
    }

    internal static void Bound(Project project, ProjectInstance instance, string root, string sdkRoot)
    {
        foreach (var kind in new[] { "EditorConfigFiles", "GlobalAnalyzerConfigFiles" })
        {
            var ambient = project.GetItems(kind).Where(item => IsAmbient(item, root, sdkRoot))
                .GroupBy(item => item.GetMetadataValue("FullPath"), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            foreach (var item in instance.GetItems(kind).ToArray())
            {
                var path = item.GetMetadataValue("FullPath");
                if (ambient.TryGetValue(path, out var count) && count != 0)
                {
                    instance.RemoveItem(item);
                    ambient[path] = count - 1;
                }
            }
        }
    }
}
