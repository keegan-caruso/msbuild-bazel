using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

namespace RulesMSBuild;

// Sync selects the default and the runner rechecks it before writing.
// Disallow nested projects in either discovery order. Siblings can share
// ancestors because their private bin and obj directories are disjoint.
internal sealed class SandboxProjectFolders
{
    private readonly HashSet<string> folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> parents = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsWorkspacePath(string path) => RelativePathComponents.IsSafeRelative(path) &&
        !path.Split('/').Any(part => part.StartsWith('.') || part.ToLowerInvariant() is "external" or "bazel-out" or "bin" or "obj");

    internal bool TryAdd(string project, string[] outputs)
    {
        var folder = RelativePathComponents.LogicalParent(project);
        if (folder is null || !IsWorkspacePath(project) || parents.Contains(folder) || !folders.Add(folder))
        {
            return false;
        }
        for (var parent = RelativePathComponents.LogicalParent(folder); parent is not null; parent = RelativePathComponents.LogicalParent(parent))
        {
            if (folders.Contains(parent))
            {
                return false;
            }
            parents.Add(parent);
        }
        return outputs.All(path => RelativePathComponents.IsSafeRelative(path) &&
            (path.StartsWith(folder + "/bin/", StringComparison.Ordinal) || path.StartsWith(folder + "/obj/", StringComparison.Ordinal)));
    }
}

// Traversal and NoTargets import the .NET SDK without compiling an assembly.
// Keep evaluated properties intact; only artifact/cache classification differs.
internal static class GraphProjectKind
{
    // C++/CLI can consume implementation DLLs through custom reference items.
    // F# inline bodies and optimization metadata live in implementation DLLs.
    internal static HashSet<ProjectGraphNode> ImplementationReferenceNodes(ProjectGraph graph)
    {
        var result = new HashSet<ProjectGraphNode>();
        var pending = new Stack<ProjectGraphNode>(graph.ProjectNodes.Where(node =>
            Path.GetExtension(node.ProjectInstance.FullPath).ToLowerInvariant() is ".fsproj" or ".vcxproj"));
        while (pending.TryPop(out var current))
        {
            if (!result.Add(current))
            {
                continue;
            }
            foreach (var consumer in current.ReferencingProjects)
            {
                pending.Push(consumer);
            }
        }
        return result;
    }

    internal static bool IsTraversal(ProjectInstance project) =>
        project.GetPropertyValue("UsingMicrosoftTraversalSdk").Equals("true", StringComparison.OrdinalIgnoreCase);

    internal static bool IsNoTargets(ProjectInstance project) =>
        project.GetPropertyValue("UsingMicrosoftNoTargetsSdk").Equals("true", StringComparison.OrdinalIgnoreCase);

    internal static bool HasAssembly(ProjectInstance project) =>
        !IsTraversal(project) && !IsNoTargets(project) && project.GetPropertyValue("TargetPath").Length != 0;

    internal static bool IsReferenceExecutable(ProjectInstance project) =>
        project.GetPropertyValue("OutputType") is "Exe" or "WinExe" &&
        project.GetPropertyValue("ProduceReferenceAssembly").Equals("true", StringComparison.OrdinalIgnoreCase);

    internal static string? ReferenceAssemblyPath(ProjectInstance project)
    {
        var directory = Path.GetDirectoryName(project.FullPath)!;
        var reference = project.GetPropertyValue("TargetRefPath");
        if (reference.Length != 0)
        {
            return Path.GetFullPath(reference.Replace('\\', '/'), directory);
        }
        var target = project.GetPropertyValue("TargetPath");
        if (target.Length == 0)
        {
            return null;
        }
        var intermediate = project.GetPropertyValue("IntermediateOutputPath");
        return Path.GetFullPath(Path.Combine(intermediate.Replace('\\', '/'), "ref", Path.GetFileName(target.Replace('\\', '/'))), directory);
    }
}
