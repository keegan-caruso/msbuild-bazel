using Microsoft.Build.Evaluation;
using Microsoft.Build.Graph;

namespace RulesMSBuild.ProjectSync;

internal static class NuGetGraph
{
    // Traversal Restore can skip projects with failed SDK resolution and still
    // exit successfully. Require a complete evaluation before publishing locks.
    internal static (string[] Missing, Dictionary<string, Dictionary<string, string>> HelperProperties) Evaluate(
        string root, IEnumerable<string> entries, Dictionary<string, string> defaults,
        GraphMappings mappings, HashSet<string> restored)
    {
        var previous = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(root);
            using var collection = new ProjectCollection();
            var graph = new ProjectGraph(entries.Select(entry => new ProjectGraphEntryPoint(Path.Combine(root, entry), GraphEntryProperties.For(entry, defaults, mappings.EntryProperties)
                .Where(pair => !pair.Key.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase))), collection,
                // Use MSBuild's ProjectInstance evaluator. Project.FromFile also
                // collects conditioned properties inside false item groups; an
                // outer build can then evaluate functions needing an inner TFM.
                null);
            var missing = new SortedSet<string>(StringComparer.Ordinal);
            var selected = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (var node in graph.ProjectNodes)
            {
                var project = node.ProjectInstance;
                var path = WorkspaceView.Safe(Path.GetRelativePath(root, project.FullPath).Replace('\\', '/'));
                if (mappings.CppCliHelpers.TryGetValue(path, out var helper))
                {
                    if (selected.ContainsKey(path) || restored.Contains(path))
                    {
                        throw new InvalidDataException("Ambiguous C++/CLI helper owner: " + path);
                    }

                    helper.ValidateNode(root, project);
                    // Preserve the selected node's configuration, including entry overrides.
                    var globals = project.GlobalProperties.ToDictionary(StringComparer.OrdinalIgnoreCase);
                    globals.Remove("NETCoreSdkBundledVersionsProps");
                    selected.Add(path, globals);
                }
                else if (!restored.Contains(path))
                {
                    var style = project.GetPropertyValue("RestoreProjectStyle");
                    missing.Add(style.Length == 0 ? path : $"{path} (RestoreProjectStyle={style})");
                }
            }
            if (selected.Count != mappings.CppCliHelpers.Count)
            {
                throw new InvalidDataException("C++/CLI helper outside the selected graph: " + string.Join(", ", mappings.CppCliHelpers.Keys.Except(selected.Keys)));
            }

            return ([.. missing], selected);
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }
}
