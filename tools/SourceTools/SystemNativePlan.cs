namespace RulesMSBuild.SourceTools;

internal sealed class SystemNativePlan(NativePlan plan)
{
    internal const string Selected = "src/runtime/src/native/libs/System.Native/pal_time.c";
    internal static readonly Dictionary<string, string> Libraries = new(StringComparer.Ordinal)
    {
        ["System.Native/libSystem.Native.so"] = "shared",
        ["System.Native/libSystem.Native.a"] = "static",
        ["minipal/libminipal.a"] = "minipal",
    };

    internal static (Dictionary<string, string[]> Objects, Dictionary<string, string[]> Links) Commands(IEnumerable<string> lines)
    {
        var objects = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var links = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var words = NativePlan.Words(line);
            if (words.Contains("-c", StringComparer.Ordinal))
            {
                var output = NativePlan.Value(words, "-o");
                if (!objects.TryAdd(output, words))
                {
                    throw new InvalidDataException("Duplicate compile output: " + output);
                }
            }
            else
            {
                var outputs = words.Contains("-shared", StringComparer.Ordinal)
                    ? [NativePlan.Value(words, "-o")] : Libraries.Keys.Where(name => words.Contains(name, StringComparer.Ordinal)).ToArray();
                if (outputs.Length != 1 || !links.TryAdd(outputs[0], words))
                {
                    throw new InvalidDataException("Unexpected Ninja command: " + line);
                }
            }
        }
        if (!links.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(Libraries.Keys))
        {
            throw new InvalidDataException("Expected the System.Native and minipal links");
        }

        return (objects, links);
    }

    internal void Project(string root, string cwd, string destination)
    {
        var logicalRoot = Path.GetFullPath(root);
        root = NativePlan.Canonical(root);
        cwd = NativePlan.Canonical(cwd);
        var prefixes = new[] { logicalRoot, root }.Distinct().OrderByDescending(value => value.Length).ToArray();
        string Relocate(string value)
        {
            foreach (var prefix in prefixes)
            {
                value = value.Replace(prefix, NativePlan.Root, StringComparison.Ordinal);
            }

            return value;
        }
        void Write(string folder, string[] args, string output, string? source = null) => NativePlan.Write(folder,
            new(NativePlan.Relative(root, cwd), Relocate(output), args.Select(Relocate).ToArray(), source));
        var (objects, links) = Commands(plan.Ninja(cwd, "commands", "System.Native", "System.Native-Static"));
        foreach (var (output, link) in links)
        {
            var group = Libraries[output];
            var folder = Path.Combine(destination, group);
            if (group == "shared")
            {
                foreach (var name in new[] { "verify-entrypoints.sh", "System.Native/entrypoints.c" })
                {
                    var path = "src/runtime/src/native/libs/" + name;
                    NativePlan.Stage(Path.Combine(root, path), Path.Combine(folder, "files", path));
                }
            }

            Write(folder, link, output);
            foreach (var obj in link.Where(word => word.EndsWith(".o", StringComparison.Ordinal)))
            {
                if (!objects.Remove(obj, out var command))
                {
                    throw new InvalidDataException("Missing compile command: " + obj);
                }

                var source = NativePlan.Canonical(Path.Combine(cwd, NativePlan.Value(command, "-c")));
                var path = NativePlan.Relative(root, source);
                var directory = Path.Combine(destination, path == Selected ? "selected" : "common", group, Path.GetFileName(obj));
                if (Directory.Exists(directory))
                {
                    throw new InvalidDataException("Duplicate object basename: " + obj);
                }

                NativePlan.Stage(source, Path.Combine(directory, "source.c"));
                foreach (var header in plan.Dependencies(command, cwd).Where(header => header != source))
                {
                    NativePlan.Stage(header, Path.Combine(directory, "files", NativePlan.Relative(root, header)));
                }

                Write(directory, command, obj, path);
            }
        }
        if (objects.Count != 0)
        {
            throw new InvalidDataException("Unconsumed object files: " + string.Join(", ", objects.Keys));
        }

        foreach (var group in new[] { "shared", "static" })
        {
            if (!Directory.Exists(Path.Combine(destination, "selected", group, "pal_time.c.o")))
            {
                throw new InvalidDataException("Missing " + group + " pal_time.c compile action");
            }
        }
    }

    internal void Run(string directory, string destination, string[] inputs, string root)
    {
        var data = NativePlan.Read(directory);
        var args = data.Args.Select(word => word.Replace(NativePlan.Root, root, StringComparison.Ordinal)).ToArray();
        var cwd = Path.Combine(root, data.Cwd);
        var output = Path.Combine(cwd, data.Output.Replace(NativePlan.Root, root, StringComparison.Ordinal));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        NativePlan.StageFiles(directory, root);
        NativePlan.StageIncludes(data.Args, args, root);
        if (data.Source != null)
        {
            NativePlan.Stage(inputs[0], Path.Combine(root, data.Source));
        }
        else
        {
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in inputs)
            {
                foreach (var file in Directory.Exists(item) ? Directory.EnumerateFiles(item) : [item])
                {
                    if (!paths.TryAdd(Path.GetFileName(file), file))
                    {
                        throw new InvalidDataException("Duplicate link input: " + Path.GetFileName(file));
                    }
                }
            }

            foreach (var word in args)
            {
                if (word.EndsWith(".o", StringComparison.Ordinal) || (word == "minipal/libminipal.a" && word != data.Output))
                {
                    if (!paths.Remove(Path.GetFileName(word), out var file))
                    {
                        throw new InvalidDataException("Missing link input: " + word);
                    }

                    NativePlan.Stage(file, Path.Combine(cwd, word));
                }
            }

            if (paths.Count != 0)
            {
                throw new InvalidDataException("Unconsumed link inputs: " + string.Join(", ", paths.Keys));
            }

            if (data.Output.EndsWith(".so", StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(Path.Combine(root, "src/runtime/src/native/libs/verify-entrypoints.sh"), (UnixFileMode)0x1ed);
                }

                Directory.CreateDirectory(Path.Combine(cwd, "System.Native/CMakeFiles/System.Native.dir"));
            }
        }
        var command = new List<string>();
        foreach (var word in args.Append("&&"))
        {
            if (word != "&&")
            {
                command.Add(word);
                continue;
            }
            if (command is ["cd", var path])
            {
                cwd = Path.GetFullPath(Path.Combine(cwd, path));
            }
            else if (command is not [":"])
            {
                if (command.Count == 0)
                {
                    throw new InvalidDataException("Empty native command");
                }

                plan.Execute(command.ToArray(), cwd);
            }
            command.Clear();
        }
        NativePlan.Stage(output, destination);
    }
}
