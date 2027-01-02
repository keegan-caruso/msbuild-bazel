using Microsoft.Build.Execution;

namespace RulesMSBuild.ProjectSync;

internal static class CompileGlobs
{
    internal static string[] Qualify(ISourceInventory inventory, string evaluationRoot, ProjectInstance project,
        ProjectBinding binding, IEnumerable<string> fixedInputs, IEnumerable<string> reserved, string[] outputDirectories)
    {
        var patterns = binding.CompileGlobs.Order(StringComparer.Ordinal).ToArray();
        if (patterns.Length == 0)
        {
            return patterns;
        }
        if (project.GetPropertyValue("Language") != "C#")
        {
            throw new InvalidDataException("Compile globs require a C# project: " + project.FullPath);
        }
        var projectDir = Path.GetDirectoryName(project.FullPath)!;
        string Relative(string path) => Path.GetRelativePath(evaluationRoot, Path.GetFullPath(path.Replace('\\', '/'), projectDir)).Replace('\\', '/');
        var compiler = project.GetItems("Compile").Select(item => Relative(item.EvaluatedInclude)).ToHashSet(StringComparer.Ordinal);
        var other = MSBuildPolicy.NonCompileItemKinds
            .Concat(binding.InputItems.Keys).SelectMany(project.GetItems).Select(item => Relative(item.EvaluatedInclude))
            .Concat(fixedInputs).Concat(reserved).ToArray();
        var verifiedDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pattern in patterns)
        {
            var compiled = GraphSourcePattern.Compile(pattern);
            if (inventory.HasPackageOrLink(compiled.Directory, verifiedDirectories) ||
                outputDirectories.Any(compiled.OverlapsDirectory))
            {
                throw new InvalidDataException("Compile glob overlaps a package, link or owned output: " + pattern);
            }
            var members = inventory.Members(compiled);
            if (members.Any(inventory.IsUnsafeMember) ||
                !members.ToHashSet(StringComparer.Ordinal).SetEquals(compiler.Where(compiled.Matches)) ||
                other.Any(compiled.Matches))
            {
                throw new InvalidDataException("Compile glob must select exactly authored Compile-only files: " + pattern);
            }
        }
        return patterns;
    }
}
