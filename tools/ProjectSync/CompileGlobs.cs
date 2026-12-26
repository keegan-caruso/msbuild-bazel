using Microsoft.Build.Execution;

namespace RulesMSBuild.ProjectSync;

internal static class CompileGlobs
{
    internal static string[] Qualify(string root, string evaluationRoot, ProjectInstance project, ProjectBinding binding,
        IEnumerable<string> fixedInputs, IEnumerable<string> reserved, IEnumerable<string> outputs, IEnumerable<string> outputDirectories, IEnumerable<string> boundPaths, IReadOnlySet<string>? declaredSources)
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
            .Concat(fixedInputs).Concat(reserved).Concat(outputs).Concat(boundPaths).ToArray();
        var verifiedDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pattern in patterns)
        {
            var compiled = GraphSourcePattern.Compile(pattern);
            if (SourceGlobs.HasPackageOrLink(root, compiled.Directory, verifiedDirectories, declaredSources) ||
                outputDirectories.Any(compiled.OverlapsDirectory))
            {
                throw new InvalidDataException("Compile glob overlaps a package, link or owned output: " + pattern);
            }
            var members = declaredSources is not null
                ? DeclaredMembers(compiled, declaredSources)
                : compiled.Members(root, checkPackages: true);
            if (members.Any(path => Path.GetFileName(path).StartsWith('.') ||
                    (declaredSources is null && SourceGlobs.IsAuthoredLink(root, path, declaredSources))) ||
                !members.ToHashSet(StringComparer.Ordinal).SetEquals(compiler.Where(compiled.Matches)) ||
                other.Any(compiled.Matches))
            {
                throw new InvalidDataException("Compile glob must select exactly authored Compile-only files: " + pattern);
            }
        }
        return patterns;
    }

    private static string[] DeclaredMembers(CompiledGraphSourcePattern compiled, IReadOnlySet<string> declaredSources)
    {
        var members = new List<string>();
        foreach (var path in declaredSources)
        {
            if (!path.StartsWith(compiled.Prefix, StringComparison.Ordinal))
            {
                continue;
            }
            var remainder = path.AsSpan(compiled.Prefix.Length);
            var lastSlash = remainder.LastIndexOf('/');
            var fileName = lastSlash < 0 ? remainder : remainder[(lastSlash + 1)..];
            var subDirs = lastSlash < 0 ? ReadOnlySpan<char>.Empty : remainder[..lastSlash];
            if (!compiled.Recursive && lastSlash >= 0)
            {
                continue;
            }
            if (compiled.Recursive && HasExcludedSegment(subDirs))
            {
                continue;
            }
            if (fileName.SequenceEqual("BUILD") || fileName.SequenceEqual("BUILD.bazel"))
            {
                if (compiled.Directory.Length != 0 || lastSlash >= 0)
                {
                    throw new InvalidDataException("Compile glob crosses a Bazel package: " + compiled.Pattern);
                }
                continue;
            }
            if (fileName.EndsWith(".cs", StringComparison.Ordinal))
            {
                members.Add(path);
            }
        }
        members.Sort(StringComparer.Ordinal);
        return members.ToArray();
    }

    private static bool HasExcludedSegment(ReadOnlySpan<char> dirs)
    {
        while (!dirs.IsEmpty)
        {
            var slash = dirs.IndexOf('/');
            var segment = slash < 0 ? dirs : dirs[..slash];
            if (GraphSourcePattern.ExcludedDirectory(segment))
            {
                return true;
            }
            dirs = slash < 0 ? ReadOnlySpan<char>.Empty : dirs[(slash + 1)..];
        }
        return false;
    }
}
