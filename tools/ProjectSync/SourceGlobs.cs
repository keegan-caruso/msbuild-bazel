namespace RulesMSBuild.ProjectSync;

// Compact repeated directory prefixes, retaining exact membership for analysis.
internal sealed record SourceGlobs(string Declaration, string Expression, string Load)
{
    internal static SourceGlobs Create(ISourceInventory inventory, string[] sources, IEnumerable<string> compilerSources, string[] compileGlobs)
    {
        var compiledGlobs = compileGlobs.Select(GraphSourcePattern.Compile).ToArray();
        var originalSources = sources;
        if (compiledGlobs.Length != 0)
        {
            sources = sources.Where(path => !compiledGlobs.Any(compiled => compiled.Matches(path))).ToArray();
        }
        var explicitFiles = sources.ToHashSet(StringComparer.Ordinal);
        var patterns = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        var verifiedDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in compilerSources.Intersect(sources, StringComparer.Ordinal)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal))
            .GroupBy(path => Path.GetDirectoryName(path)!.Replace('\\', '/'))
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var directory = group.Key;
            if (directory.Length == 0 || directory.Split('/').Any(GraphSourcePattern.ExcludedDirectory) ||
                directory.IndexOfAny(['*', '?', '[', ']', ':']) >= 0 || inventory.HasPackageOrLink(directory, verifiedDirectories))
            {
                continue;
            }
            var wanted = group.Distinct().Order(StringComparer.Ordinal).ToArray();
            var pattern = directory + "/*.cs";
            var matches = inventory.Members(GraphSourcePattern.Compile(pattern));
            if (!matches.SequenceEqual(wanted) || matches.Any(inventory.IsUnsafeMember))
            {
                continue;
            }
            var names = wanted.Select(path => Path.GetFileName(path)!).ToArray();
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
}
