namespace RulesMSBuild;

// The caller supplies either a runfiles tree or its declared Bazel manifest.
// Logical keys remain case-sensitive, including on Windows.
internal sealed class Runfiles
{
    private readonly string? root;
    private readonly Dictionary<string, string?> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> repositories = new(StringComparer.Ordinal);

    internal static Runfiles ForLauncher(out string context, string? processPath = null)
    {
        // Do not propagate the outer launch request to child processes.
        Environment.SetEnvironmentVariable("RULES_MSBUILD_LAUNCH_REQUEST", null);
        var executable = processPath ?? Environment.ProcessPath!;
        var manifestOnly = Environment.GetEnvironmentVariable("RUNFILES_MANIFEST_ONLY") == "1";
        string? DirectoryContext(string? dir)
        {
            if (!Directory.Exists(dir))
            {
                return null;
            }
            var manifest = Path.Combine(dir, "MANIFEST");
            if (File.Exists(manifest) && (manifestOnly || OperatingSystem.IsWindows()))
            {
                return manifest;
            }
            return manifestOnly ? null : dir;
        }

        var explicitManifest = Environment.GetEnvironmentVariable("RUNFILES_MANIFEST_FILE");
        var adjacent = executable + ".runfiles_manifest";
        var inside = executable + ".runfiles/MANIFEST";
        var path = (File.Exists(explicitManifest) ? explicitManifest : null)
            ?? DirectoryContext(Environment.GetEnvironmentVariable("RUNFILES_DIR"))
            ?? DirectoryContext(Environment.GetEnvironmentVariable("TEST_SRCDIR"))
            ?? (File.Exists(adjacent) ? adjacent : null)
            ?? (File.Exists(inside) ? inside : null)
            ?? DirectoryContext(executable + ".runfiles")
            ?? throw new InvalidDataException("Missing Bazel runfiles");
        context = Path.GetFullPath(path);
        return new Runfiles(context);
    }

    internal static bool TryResolveLaunchRequest(string? executable, out string requestPath, out Runfiles files, out string context)
    {
        requestPath = "";
        files = null!;
        context = "";
        // Only a renamed Windows apphost is a launcher. Never let a stale
        // environment or adjacent file divert a normal ArtifactTools command.
        if (executable is null || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var name = Path.GetFileNameWithoutExtension(executable);
        if (name.Equals("ArtifactTools", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (Environment.GetEnvironmentVariable("RULES_MSBUILD_LAUNCH_REQUEST") is { Length: > 0 } request)
        {
            files = ForLauncher(out context, executable);
            requestPath = files.Resolve(request);
            return true;
        }
        var sibling = Path.ChangeExtension(executable, ".launch.json");
        if (!File.Exists(sibling))
        {
            return false;
        }
        files = ForLauncher(out context, executable);
        requestPath = sibling;
        return true;
    }

    internal Runfiles(string rootOrManifest)
    {
        var path = Path.GetFullPath(rootOrManifest);
        if (Directory.Exists(path))
        {
            root = path;
        }
        else
        {
            ReadManifest(path);
        }

        // Launch requests use the main repository's apparent names, like rlocation key ''.
        var mapping = root is null ? ResolveManifest("_repo_mapping") : Path.Combine(root, "_repo_mapping");
        if (File.Exists(mapping))
        {
            foreach (var line in File.ReadLines(mapping))
            {
                if (!line.StartsWith(',') || line.StartsWith(",,", StringComparison.Ordinal))
                {
                    continue;
                }
                var fields = line.Split(',');
                if (fields.Length != 3 || fields[2].Contains('/'))
                {
                    throw new InvalidDataException("Invalid runfiles repository mapping: " + line);
                }
                Safe(fields[2]);
                repositories.Add(fields[1], fields[2]);
            }
        }
    }

    private void ReadManifest(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Missing runfiles directory or manifest", path);
        }
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0)
            {
                throw new InvalidDataException("Empty runfiles manifest entry");
            }
            var escaped = line[0] == ' ';
            var record = escaped ? line[1..] : line;
            var separator = record.IndexOf(' ');
            if (separator < 0)
            {
                throw new InvalidDataException("Missing runfiles manifest separator: " + record);
            }
            var logical = record[..separator];
            string? physical = record[(separator + 1)..];
            if (escaped)
            {
                logical = Decode(logical);
                physical = Decode(physical);
            }
            Safe(logical);
            if (physical.Contains('\0'))
            {
                throw new InvalidDataException("Invalid runfiles manifest target: " + logical);
            }
            // Empty runfiles have no physical target. Keep their exact key to shadow directory entries.
            var absolute = Path.IsPathFullyQualified(physical);
            physical = physical.Length == 0 ? null : absolute ? Path.GetFullPath(physical) : physical;
            var comparer = absolute ? RelativePathComponents.NativeComparer : StringComparer.Ordinal;
            if (entries.TryGetValue(logical, out var previous) && !comparer.Equals(previous, physical))
            {
                throw new InvalidDataException("Conflicting duplicate runfiles manifest entry: " + logical);
            }
            entries[logical] = physical;
        }
    }

    internal string Resolve(string logicalPath)
    {
        Safe(logicalPath);
        var slash = logicalPath.IndexOf('/');
        if (slash > 0 && repositories.TryGetValue(logicalPath[..slash], out var canonical))
        {
            logicalPath = canonical + logicalPath[slash..];
        }
        return root is null
            ? ResolveManifest(logicalPath) ?? throw new FileNotFoundException("Missing declared runfile: " + logicalPath)
            : Path.GetFullPath(logicalPath, root);
    }

    private string? ResolveManifest(string logicalPath, int depth = 0)
    {
        // Match rules_shell's limit on unresolved symlink chains.
        if (depth > 32)
        {
            throw new InvalidDataException("Too many runfiles symlinks: " + logicalPath);
        }
        for (var end = logicalPath.Length; end > 0; end = logicalPath.LastIndexOf('/', end - 1))
        {
            var key = logicalPath[..end];
            if (!entries.TryGetValue(key, out var target))
            {
                continue;
            }
            if (target is null)
            {
                return null;
            }
            if (Path.IsPathFullyQualified(target))
            {
                return end == logicalPath.Length ? target : Path.GetFullPath(logicalPath[(end + 1)..], target);
            }
            // Relative targets are symlinks in the logical runfiles tree, never paths under cwd.
            var parent = RelativePathComponents.LogicalParent(key);
            var parts = parent is null ? new List<string>() : parent.Split('/').ToList();
            var relative = target.Replace(Path.DirectorySeparatorChar, '/') + logicalPath[end..];
            foreach (var part in relative.Split('/'))
            {
                if (part == "..")
                {
                    if (parts.Count == 0)
                    {
                        throw new InvalidDataException("Runfiles symlink escapes the tree: " + key);
                    }
                    parts.RemoveAt(parts.Count - 1);
                }
                else if (part is not ("" or "."))
                {
                    parts.Add(part);
                }
            }
            var next = string.Join('/', parts);
            Safe(next);
            return ResolveManifest(next, depth + 1);
        }
        return null;
    }

    private static void Safe(string path)
    {
        if (!RelativePathComponents.IsSafeRelative(path) || path.Contains('\0'))
        {
            throw new InvalidDataException("Expected a safe logical runfiles path: " + path);
        }
    }

    private static string Decode(string value)
    {
        var result = new System.Text.StringBuilder();
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '\\')
            {
                if (++index == value.Length)
                {
                    throw new InvalidDataException("Incomplete runfiles manifest escape");
                }
                character = value[index] switch
                {
                    's' => ' ',
                    'n' => '\n',
                    'b' => '\\',
                    _ => throw new InvalidDataException("Unknown runfiles manifest escape"),
                };
            }
            result.Append(character);
        }
        return result.ToString();
    }
}
