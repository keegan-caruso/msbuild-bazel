namespace RulesMSBuild.ProjectSync;

// Compact repeated directory prefixes, retaining exact membership for analysis.
internal sealed record SourceGlobs(string Declaration, string Expression, string Load)
{
    internal static SourceGlobs Create(string root, string[] sources, IEnumerable<string> compilerSources, string[]? compileGlobs = null, IReadOnlySet<string>? declaredSources = null)
    {
        compileGlobs ??= [];
        var compiledGlobs = compileGlobs.Select(GraphSourcePattern.Compile).ToArray();
        var originalSources = sources;
        if (compiledGlobs.Length != 0)
        {
            sources = sources.Where(path => !compiledGlobs.Any(compiled => compiled.Matches(path))).ToArray();
        }
        var explicitFiles = sources.ToHashSet(StringComparer.Ordinal);
        var patterns = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        var verifiedDirectories = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, string[]>? declaredByDirectory = null;
        if (declaredSources is not null)
        {
            declaredByDirectory = declaredSources
                .Where(path => path.EndsWith(".cs", StringComparison.Ordinal))
                .GroupBy(path => Path.GetDirectoryName(path)!.Replace('\\', '/'), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        }
        foreach (var group in compilerSources.Intersect(sources, StringComparer.Ordinal)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal))
            .GroupBy(path => Path.GetDirectoryName(path)!.Replace('\\', '/'))
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var directory = group.Key;
            if (directory.Length == 0 || directory.Split('/').Any(part => part is "bin" or "obj" || part.StartsWith('.')) ||
                directory.IndexOfAny(['*', '?', '[', ']', ':']) >= 0 || HasPackageOrLink(root, directory, verifiedDirectories, declaredSources))
            {
                continue;
            }
            var wanted = group.Distinct().Order(StringComparer.Ordinal).ToArray();
            string[] matches;
            if (declaredByDirectory is not null)
            {
                if (!declaredByDirectory.TryGetValue(directory, out matches!))
                {
                    continue;
                }
            }
            else
            {
                var physical = Path.Combine(root, directory);
                if (!Directory.Exists(physical))
                {
                    continue;
                }
                matches = Directory.EnumerateFiles(physical)
                    .Where(path => path.EndsWith(".cs", StringComparison.Ordinal))
                    .Select(path => directory + "/" + Path.GetFileName(path)).Order(StringComparer.Ordinal).ToArray();
            }
            // Bazel's compound *.cs pattern does not match dot-prefixed files.
            if (!matches.SequenceEqual(wanted) || matches.Any(path => Path.GetFileName(path).StartsWith('.') ||
                (declaredSources is null && IsAuthoredLink(root, path, declaredSources))))
            {
                continue;
            }
            var names = wanted.Select(path => Path.GetFileName(path)!).ToArray();
            var pattern = directory + "/*.cs";
            if (StarlarkLiteral.Serialize(new Dictionary<string, string[]> { [pattern] = names }).Length >= StarlarkLiteral.Serialize(wanted).Length)
            {
                continue;
            }
            patterns.Add(pattern, names);
            explicitFiles.ExceptWith(wanted);
        }
        var load = "load(\"@rules_msbuild//msbuild:sync.bzl\", \"sync_source_globs\")\n";
        var declaration = "    sync_source_globs(name = name + \"_sources\", globs = " + StarlarkLiteral.Serialize(patterns) + (compileGlobs.Length == 0 ? "" : ", compile_globs = " + StarlarkLiteral.Serialize(compileGlobs)) + ")\n";
        var expression = StarlarkLiteral.Serialize(explicitFiles.Order(StringComparer.Ordinal).ToArray()) + " + [\":\" + name + \"_sources\"]";
        if (compileGlobs.Length != 0)
        {
            return new(declaration, expression, load);
        }
        var literal = StarlarkLiteral.Serialize(originalSources);
        return patterns.Count != 0 && declaration.Length + expression.Length + load.Length < literal.Length
            ? new(declaration, expression, load)
            : new("", literal, "");
    }

    // Only the exact links created for Bazel's declared source list represent
    // ordinary files. Keep rejecting authored links during local sync.
    internal static bool IsAuthoredLink(string root, string path, IReadOnlySet<string>? declaredSources)
    {
        var file = Path.Combine(root, path);
        return (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 &&
            (declaredSources?.Contains(path) != true || new FileInfo(file).LinkTarget != Path.GetFullPath(path));
    }

    internal static bool HasPackageOrLink(
        string root,
        string directory,
        HashSet<string>? verifiedDirectories = null,
        IReadOnlySet<string>? declaredSources = null)
    {
        if (directory.Length == 0)
        {
            return false;
        }
        if (declaredSources is not null)
        {
            var prefix = "";
            foreach (var part in directory.Split('/'))
            {
                prefix = prefix.Length == 0 ? part : prefix + "/" + part;
                if (verifiedDirectories is not null && verifiedDirectories.Contains(prefix))
                {
                    continue;
                }
                if (declaredSources.Contains(prefix + "/BUILD") || declaredSources.Contains(prefix + "/BUILD.bazel"))
                {
                    return true;
                }
                verifiedDirectories?.Add(prefix);
            }
            return false;
        }
        var current = root;
        foreach (var part in directory.Split('/'))
        {
            current = Path.Combine(current, part);
            if (verifiedDirectories is not null && verifiedDirectories.Contains(current))
            {
                continue;
            }
            if (new FileInfo(current).LinkTarget is not null ||
                (OperatingSystem.IsWindows() && new DirectoryInfo(current).LinkTarget is not null))
            {
                return true;
            }
            if (!Directory.Exists(current))
            {
                return false;
            }
            if (File.Exists(Path.Combine(current, "BUILD")) || File.Exists(Path.Combine(current, "BUILD.bazel")))
            {
                return true;
            }
            verifiedDirectories?.Add(current);
        }
        return false;
    }
}
