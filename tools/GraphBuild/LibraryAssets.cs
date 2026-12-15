using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// Use NuGet's resolved targets, including transitive dependencies and every
// project in the graph. Keep whole selected folders for XML docs and symbols.
internal static class LibraryAssets
{
    internal static HashSet<string>? Select(GraphContract contract, string root, string[] files)
    {
        if (!files.All(IsLibraryFile))
        {
            return null;
        }
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in contract.Projects.Keys)
        {
            var directory = Path.Combine(root, Path.GetDirectoryName(project)!, "obj");
            // GeneratePathProperty exposes the entire package to authored items.
            var props = Path.Combine(directory, Path.GetFileName(project) + ".nuget.g.props");
            if (File.ReadAllText(props).Contains("<Pkg", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            using var stream = File.OpenRead(Path.Combine(directory, "project.assets.json"));
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.GetProperty("version").GetInt32() is not (3 or 4))
            {
                return null;
            }
            var libraries = document.RootElement.GetProperty("libraries");
            foreach (var target in document.RootElement.GetProperty("targets").EnumerateObject())
            {
                foreach (var item in target.Value.EnumerateObject())
                {
                    if (item.Value.GetProperty("type").GetString() == "package" && !AddFolders(item, libraries, selected))
                    {
                        return null;
                    }
                }
            }
        }
        return selected.Count == 0 ? null : selected;
    }

    private static bool AddFolders(JsonProperty item, JsonElement libraries, HashSet<string> selected)
    {
        if (!libraries.GetProperty(item.Name).TryGetProperty("path", out var path) || path.GetString() is not { } package)
        {
            return false;
        }
        foreach (var group in item.Value.EnumerateObject())
        {
            if (group.Name is "type" or "dependencies" or "frameworkAssemblies" or "frameworkReferences")
            {
                continue;
            }
            if (group.Name is not ("compile" or "runtime"))
            {
                return false;
            }
            foreach (var asset in group.Value.EnumerateObject())
            {
                if (asset.Name.Split('/') is not ["lib" or "ref", _, _])
                {
                    return false;
                }
                selected.Add(".nuget/" + package + "/" + Path.GetDirectoryName(asset.Name));
            }
        }
        return true;
    }

    private static bool IsLibraryFile(string path) => path.Split('/') switch
    {
        [".nuget", _, _, var name] => name is ".nupkg.metadata" or ".signature.p7s" ||
            Path.GetExtension(name).ToLowerInvariant() is ".nupkg" or ".sha512" or ".nuspec" or ".txt" or ".md" or ".png",
        [".nuget", _, _, "lib" or "ref", _, var name] => name == "_._" ||
            Path.GetExtension(name).ToLowerInvariant() is ".dll" or ".xml" or ".pdb",
        _ => false,
    };

    internal static bool Keep(string path, HashSet<string> selected) =>
        path.Split('/') is [".nuget", _, _, "lib" or "ref", _, _]
            ? selected.Contains(Path.GetDirectoryName(path)!)
            : !path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase);
}
