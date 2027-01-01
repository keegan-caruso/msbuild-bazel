using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RulesMSBuild.SourceTools;

internal sealed class CoreClrPlan(NativePlan plan)
{
    internal static string Key(string name) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..16] + "-" + Path.GetFileName(name);

    internal static (string[] Link, Dictionary<string, string[]> Objects) Model(IEnumerable<string> lines, string library)
    {
        var objects = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string[]? link = null;
        foreach (var line in lines)
        {
            if (!line.Contains(" -o ", StringComparison.Ordinal))
            {
                continue;
            }

            var args = NativePlan.Words(line);
            var output = NativePlan.Value(args, "-o");
            if (output == library)
            {
                if (link != null || args is not [":", "&&", .., "&&", ":"] || args.Count(word => word == "&&") != 2)
                {
                    throw new InvalidDataException("Unexpected link: " + line);
                }

                link = args[2..^2];
            }
            else if (args.Contains("-c", StringComparer.Ordinal) && output.EndsWith(".o", StringComparison.Ordinal))
            {
                if (args.Contains("&&", StringComparer.Ordinal) || !objects.TryAdd(output, args))
                {
                    throw new InvalidDataException("Unexpected compile: " + line);
                }
            }
        }
        if (link == null || !link.Contains("-shared", StringComparer.Ordinal))
        {
            throw new InvalidDataException("No shared library command for " + library);
        }

        var direct = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var word in link.Where(word => word.EndsWith(".o", StringComparison.Ordinal)))
        {
            direct[word] = objects.TryGetValue(word, out var args) ? args : throw new InvalidDataException("Missing compile: " + word);
        }

        return (link, direct);
    }

    internal IEnumerable<(string Owner, string Target, bool OrderOnly)> Edges(string cwd, string[] targets)
    {
        var inputs = false;
        var owner = "";
        foreach (var line in plan.Ninja(cwd, "query", targets))
        {
            if (line.EndsWith(':') && !line.StartsWith(' '))
            {
                owner = line[..^1];
                inputs = false;
            }
            else if (line.StartsWith("  input:", StringComparison.Ordinal))
            {
                inputs = true;
            }
            else if (!line.StartsWith("    ", StringComparison.Ordinal))
            {
                inputs = false;
            }
            else if (inputs)
            {
                yield return (owner, line.TrimStart(' ', '|'), line.StartsWith("    || ", StringComparison.Ordinal));
            }
        }
    }

    internal void Prepare(string cwd, string library, IEnumerable<string> objects)
    {
        var direct = objects.ToHashSet(StringComparer.Ordinal);
        var targets = plan.Ninja(cwd, "targets", "all").Select(line => line.Split(": ", 2)).ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
        var required = new SortedSet<string>(StringComparer.Ordinal);
        var descriptors = new SortedSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string[] pending = [library, .. direct];
        while (pending.Length != 0)
        {
            seen.UnionWith(pending);
            var query = pending;
            var next = new List<string>();
            foreach (var (owner, target, orderOnly) in Edges(cwd, query))
            {
                if (orderOnly && (owner == library || descriptors.Contains(owner)))
                {
                    continue;
                }

                if (!targets.TryGetValue(target, out var rule) || direct.Contains(target))
                {
                    continue;
                }

                if (target.EndsWith("/contract-descriptor.c", StringComparison.Ordinal))
                {
                    descriptors.Add(target);
                }
                else if (rule != "phony")
                {
                    required.Add(target);
                    continue;
                }
                if (seen.Add(target))
                {
                    next.Add(target);
                }
            }
            pending = next.ToArray();
        }
        if (required.Count == 0)
        {
            throw new InvalidDataException("Missing Ninja dependencies");
        }

        plan.Execute(["ninja", "-j2", .. required], cwd);
        var duplicates = direct.Where(name => File.Exists(Path.Combine(cwd, name))).Take(3).ToArray();
        if (duplicates.Length != 0)
        {
            throw new InvalidDataException("Ninja compiled direct library objects: " + string.Join(", ", duplicates));
        }

        foreach (var descriptor in descriptors)
        {
            var commands = plan.Ninja(cwd, "commands", "-s", descriptor);
            if (commands.Length != 1)
            {
                throw new InvalidDataException("Expected one CDAC command");
            }

            var args = NativePlan.Words(commands[0]);
            if (args.Length < 6 || args[0] != "cd" || args[2] != "&&" || !args[4].EndsWith("/cdac-build-tool.dll", StringComparison.Ordinal)
                || args[5] != "compose" || args.Count(word => word == "&&") != 1)
            {
                throw new InvalidDataException("Unexpected CDAC command: " + commands[0]);
            }

            plan.Execute(args[3..], args[1]);
        }
    }

    internal HashSet<string> PackPch(string root, string cwd, string pch, string output)
    {
        var records = plan.Ninja(cwd, "deps", pch);
        if (records.Length == 0 || !records[0].Contains("(VALID)", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Missing PCH dependency closure for " + pch);
        }

        var inputs = new HashSet<string>(StringComparer.Ordinal) { NativePlan.Canonical(Path.Combine(cwd, pch)) };
        foreach (var row in records.Skip(1).Where(row => row.StartsWith("    ", StringComparison.Ordinal)))
        {
            var path = NativePlan.Canonical(Path.Combine(cwd, row.Trim()));
            if (path.StartsWith(root + "/", StringComparison.Ordinal))
            {
                inputs.Add(path);
            }
        }
        if (inputs.Count == 1)
        {
            throw new InvalidDataException("No local headers for " + pch);
        }

        plan.Execute(["tar", "--mtime=@0", "--owner=0", "--group=0", "--numeric-owner", "-cf", Path.GetFullPath(output), "-C", root,
            .. inputs.Order(StringComparer.Ordinal).Select(path => NativePlan.Relative(root, path))], cwd);
        return inputs;
    }

    internal static string? Pch(string[] args)
    {
        var i = Array.IndexOf(args, "-include-pch");
        if (i < 0)
        {
            return null;
        }

        if (++i < args.Length && args[i] == "-Xclang")
        {
            i++;
        }

        return i < args.Length ? args[i] : throw new InvalidDataException("Missing PCH path");
    }

    internal void Project(string root, string cwd, string library, string selected, string destination)
    {
        root = NativePlan.Canonical(root);
        cwd = NativePlan.Canonical(cwd);
        var (link, objects) = Model(plan.Ninja(cwd, "commands", library), library);
        Prepare(cwd, library, objects.Keys);
        selected = Path.Combine(root, "src/runtime/src/coreclr", selected);
        string Normalize(string value) => value.Replace(root, NativePlan.Root, StringComparison.Ordinal);
        void Write(string folder, string output, string[] args, string? source = null, string? virtualRoot = null) => NativePlan.Write(folder,
            new(NativePlan.Relative(root, cwd), Normalize(output), args.Select(Normalize).ToArray(), source, virtualRoot));
        foreach (var name in new[] { "common", "selected", "pch", "link" })
        {
            Directory.CreateDirectory(Path.Combine(destination, name));
        }

        Write(Path.Combine(destination, "link"), library, link);
        foreach (var flag in link)
        {
            if (flag.EndsWith(".a", StringComparison.Ordinal) || flag.StartsWith("-Wl,--version-script=", StringComparison.Ordinal))
            {
                var file = Path.GetFullPath(Path.Combine(cwd, flag.StartsWith("-Wl,--version-script=", StringComparison.Ordinal) ? flag[21..] : flag));
                NativePlan.Stage(file, Path.Combine(destination, "link/files", NativePlan.Relative(root, file)));
            }
        }

        var pchs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var selectedCount = 0;
        foreach (var (obj, args) in objects)
        {
            var source = NativePlan.Canonical(Path.Combine(cwd, NativePlan.Value(args, "-c")));
            var group = source == selected ? "selected" : "common";
            if (group == "selected")
            {
                selectedCount++;
            }

            var pool = "none";
            if (Pch(args) is { } input)
            {
                var pch = NativePlan.Relative(cwd, Path.GetFullPath(Path.Combine(cwd, input)));
                pool = Key(pch) + ".tar";
                if (!pchs.ContainsKey(pool))
                {
                    pchs[pool] = PackPch(root, cwd, pch, Path.Combine(destination, "pch", pool));
                }
            }
            var folder = Path.Combine(destination, group, pool, Key(Normalize(obj)));
            NativePlan.Stage(source, Path.Combine(folder, "source"));
            foreach (var path in plan.Dependencies(args, cwd).Distinct(StringComparer.Ordinal))
            {
                if (path != source && (!pchs.TryGetValue(pool, out var headers) || !headers.Contains(path)))
                {
                    NativePlan.Stage(path, Path.Combine(folder, "files", NativePlan.Relative(root, path)));
                }
            }

            var virtualRoot = pool != "none" || File.ReadAllText(source).Contains(root, StringComparison.Ordinal) ? root : null;
            Write(folder, obj, args, NativePlan.Relative(root, source), virtualRoot);
        }
        if (selectedCount != 1)
        {
            throw new InvalidDataException("Expected one direct object for " + selected);
        }
    }

    internal void Run(string mode, string directory, string output, string[] inputs, string root)
    {
        var data = NativePlan.Read(directory);
        var cwd = Path.Combine(root, data.Cwd);
        var dest = Path.Combine(cwd, data.Output.Replace(NativePlan.Root, root, StringComparison.Ordinal));
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        NativePlan.StageFiles(directory, root);
        string[] args;
        if (mode == "compile")
        {
            var source = Path.Combine(root, data.Source ?? throw new InvalidDataException("Missing source"));
            args = data.Args.Select(word => word.Replace(NativePlan.Root, data.VirtualRoot ?? root, StringComparison.Ordinal)).ToArray();
            if (Pch(args) != null)
            {
                plan.Execute(["tar", "--no-same-owner", "-xf", Path.GetFullPath(inputs[1]), "-C", root], cwd);
            }

            NativePlan.StageIncludes(data.Args, args, root);

            if (data.VirtualRoot != null)
            {
                var overlay = Path.Combine(root, "headers.json");
                var mapping = new JsonObject
                {
                    ["version"] = 0,
                    ["use-external-names"] = false,
                    ["roots"] = new JsonArray(new JsonObject { ["type"] = "directory-remap", ["name"] = data.VirtualRoot, ["external-contents"] = root }),
                };
                File.WriteAllText(overlay, mapping.ToJsonString());
                var rewritten = new List<string>();
                for (var i = 0; i < args.Length; i++)
                {
                    // VFS remapping applies to reads, not compiler output paths.
                    if (args[i] is "-MF" or "-MT" or "-MQ")
                    {
                        i++;
                        continue;
                    }
                    if (args[i] is "-MD" or "-MMD")
                    {
                        continue;
                    }

                    if (args[i] == "-o")
                    {
                        rewritten.Add("-o");
                        rewritten.Add(dest);
                        i++;
                    }
                    else if (args[i] == "-c")
                    {
                        rewritten.Add("-c");
                        rewritten.Add(source);
                        i++;
                    }
                    else
                    {
                        rewritten.Add(args[i]);
                    }
                }
                args = [.. rewritten, "-ivfsoverlay", overlay, $"-ffile-prefix-map={root}=/_/vmr", $"-fdebug-prefix-map={root}=/_/vmr"];
            }
            NativePlan.Stage(inputs[0], source);
        }
        else if (mode == "link")
        {
            var objects = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var tree in inputs)
            {
                foreach (var file in Directory.EnumerateFiles(tree))
                {
                    if (!objects.TryAdd(Path.GetFileName(file), file))
                    {
                        throw new InvalidDataException("Duplicate link input: " + Path.GetFileName(file));
                    }
                }
            }

            foreach (var word in data.Args.Distinct(StringComparer.Ordinal))
            {
                if (word.EndsWith(".o", StringComparison.Ordinal))
                {
                    if (!objects.Remove(Key(word), out var file))
                    {
                        throw new InvalidDataException("Missing link input: " + word);
                    }

                    NativePlan.Stage(file, Path.Combine(cwd, word.Replace(NativePlan.Root, root, StringComparison.Ordinal)));
                }
                if (word.StartsWith("--dependency-file=", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(cwd, word[18..]))!);
                }
            }
            if (objects.Count != 0)
            {
                throw new InvalidDataException("Unused link inputs: " + string.Join(", ", objects.Keys));
            }

            args = data.Args.Select(word => word.Replace(NativePlan.Root, root, StringComparison.Ordinal)).ToArray();
        }
        else
        {
            throw new ArgumentException("Unexpected mode: " + mode);
        }

        plan.Execute(args, cwd);
        NativePlan.Stage(dest, output);
    }
}
