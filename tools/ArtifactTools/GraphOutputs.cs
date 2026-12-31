using System.Text.Json;
using System.Text.Json.Nodes;

namespace RulesMSBuild.ArtifactTools;

internal sealed record ProjectSelection(string Project, string? Framework = null, string? Entry = null, JsonObject? Launch = null);
internal sealed record GraphOutputRequest(string Contract, string Workspace, string Path, string Output, bool Directory = false, bool BazelInputs = false, bool Restore = false, string Target = "Build", ProjectSelection? Selection = null);
internal sealed record OutputContract(Dictionary<string, OutputDeclaration> Projects, RestoreOutputDeclaration? Restore = null,
    Dictionary<string, string[]>? ProjectOutputs = null, Dictionary<string, string[]>? PublishOutputs = null);
internal sealed record RestoreOutputDeclaration(string[] Outputs);
internal sealed record OutputDeclaration(string[]? OutputDirectories = null, string[]? OutputFiles = null, OutputDeclaration[]? Configurations = null, string[]? PackOutputFiles = null, string? PublishDirectory = null);

internal static class GraphOutputs
{
    internal static void Export(GraphOutputRequest request)
    {
        var contract = JsonSerializer.Deserialize(File.ReadAllText(request.Contract), ArtifactJson.Default.OutputContract) ?? throw new InvalidDataException("Missing graph output contract");
        string? assembly = null;
        if (request.Selection is { } selection)
        {
            var selected = SelectProject(contract, request, selection);
            request = request with
            {
                Path = selected.Directory,
                Directory = true
            };
            assembly = selected.Assembly;
        }
        var path = Staging.Safe(request.Path);
        var outputs = new DeclaredOutputs(contract, request);
        outputs.Require(path, request.Directory);
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Workspace));
        var source = Path.Combine(workspace, path);
        if (!(request.Directory ? Directory.Exists(source) : File.Exists(source)))
        {
            throw new InvalidDataException("Missing graph output: " + path);
        }
        // Check every ancestor before opening a file or enumerating a directory.
        for (var current = source; current != workspace; current = System.IO.Path.GetDirectoryName(current)!)
        {
            RejectLink(current, request.BazelInputs && current == source && !request.Directory);
        }
        if (request.Directory)
        {
            CopyTree(source, request.Output, path, outputs, request.BazelInputs);
            if (assembly is not null)
            {
                if (!File.Exists(Staging.Under(request.Output, assembly)))
                {
                    throw new InvalidDataException("Missing graph assembly: " + assembly);
                }
                WriteEntry(request.Selection!, assembly);
            }
        }
        else
        {
            Program.Copy(source, request.Output);
        }
    }

    private static (string Directory, string Assembly) SelectProject(OutputContract contract, GraphOutputRequest request, ProjectSelection selection)
    {
        var outputs = request.Target switch
        {
            "Build" => contract.ProjectOutputs,
            "Publish" => contract.PublishOutputs,
            _ => throw new InvalidDataException("Project selection requires Build or Publish")
        };
        var prefix = Staging.Safe(selection.Project) + "|";
        var matches = outputs?.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal) &&
            (string.IsNullOrEmpty(selection.Framework) || pair.Key == prefix + selection.Framework)).Take(2).ToArray();
        if (matches is not [{ Value: [var directory, var assembly, var kind] }] || !contract.Projects.ContainsKey(selection.Project))
        {
            throw new InvalidDataException($"Select one {request.Target} project/framework with project and framework: {prefix}{selection.Framework}");
        }
        if (Staging.Safe(assembly).Contains('/'))
        {
            throw new InvalidDataException("Expected an assembly filename: " + assembly);
        }
        if (selection.Entry is not null && !string.Equals(kind, "Exe", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(kind, "WinExe", StringComparison.OrdinalIgnoreCase) &&
            selection.Launch?["testOptions"]?["protocol"]?.GetValue<string>() != "vstest")
        {
            throw new InvalidDataException("Run and executable tests require an executable project: " + selection.Project);
        }
        return (directory, assembly);
    }

    private static void WriteEntry(ProjectSelection selection, string assembly)
    {
        if (selection.Entry is not { } entry)
        {
            return;
        }
        if (!assembly.EndsWith(".dll", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Expected a managed entry assembly: " + assembly);
        }
        // Keep launcher requests compatible with the released native helper.
        // Shell launchers read the filename as data, never as shell syntax.
        if (selection.Launch is { } launch)
        {
            launch["assembly"] = assembly[..^4];
            File.WriteAllText(entry, launch.ToJsonString());
        }
        else
        {
            File.WriteAllText(entry, assembly);
        }
    }

    private static void RejectLink(string path, bool bazelFile = false)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
        {
            // Bazel materializes declared tree inputs as one-hop file links.
            // Graph producers verify their outputs before publication. Do not
            // follow a directory link or a second link in the original artifact.
            var target = bazelFile ? new FileInfo(path).ResolveLinkTarget(false) : null;
            if (target is FileInfo && target.Exists && target.LinkTarget is null)
            {
                return;
            }
            throw new InvalidDataException("Graph output contains a link: " + path);
        }
    }

    private static void CopyTree(string source, string target, string relative, DeclaredOutputs outputs, bool bazelInputs)
    {
        Directory.CreateDirectory(target);
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            RejectLink(path, bazelInputs && !Directory.Exists(path));
            var directory = Directory.Exists(path);
            var name = Path.GetFileName(path);
            var destination = Path.Combine(target, name);
            var child = relative + "/" + name;
            outputs.Require(child, directory);
            if (directory)
            {
                CopyTree(path, destination, child, outputs, bazelInputs);
            }
            else
            {
                Program.Copy(path, destination);
            }
        }
    }

    private sealed class DeclaredOutputs
    {
        private readonly HashSet<string> files = new(StringComparer.Ordinal);
        private readonly HashSet<string> directories = new(StringComparer.Ordinal);

        internal DeclaredOutputs(OutputContract contract, GraphOutputRequest request)
        {
            if (request.Restore)
            {
                AddPaths(files, contract.Restore?.Outputs ?? throw new InvalidDataException("Missing Restore output contract"));
                return;
            }

            IEnumerable<OutputDeclaration> projects = request.Selection is { } selection
                ? [contract.Projects[selection.Project]] : contract.Projects.Values;
            foreach (var project in projects)
            {
                Add(project, request.Target);
                foreach (var configuration in project.Configurations ?? [])
                {
                    Add(configuration, request.Target);
                }
            }
        }

        private void Add(OutputDeclaration declaration, string target)
        {
            AddPaths(files, declaration.OutputFiles);
            AddPaths(directories, declaration.OutputDirectories);
            if (target == "Pack")
            {
                AddPaths(files, declaration.PackOutputFiles);
            }
            if (target == "Publish" && declaration.PublishDirectory is { } publish)
            {
                directories.Add(Staging.Safe(publish));
            }
        }

        private static void AddPaths(HashSet<string> destination, string[]? paths)
        {
            foreach (var path in paths ?? [])
            {
                destination.Add(Staging.Safe(path));
            }
        }

        internal void Require(string path, bool directory)
        {
            if ((directory ? directories : files).Contains(path))
            {
                return;
            }

            // Probe whole path components without allocating a string for each prefix.
            var roots = directories.GetAlternateLookup<ReadOnlySpan<char>>();
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
            {
                if (roots.Contains(path.AsSpan(0, slash)))
                {
                    return;
                }
            }

            // A container can be traversed, but each child still needs its own check.
            if (directory)
            {
                var prefix = path + "/";
                if (directories.Any(d => d.StartsWith(prefix, StringComparison.Ordinal)) ||
                    files.Any(f => f.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    return;
                }
            }
            throw new InvalidDataException("Graph output is not declared: " + path);
        }
    }
}
