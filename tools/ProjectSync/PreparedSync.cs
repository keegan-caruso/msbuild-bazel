using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

internal sealed record SyncStageFile(string Path, string File, bool Tree = false);
internal sealed record SyncStage(SyncStageFile[] Sources, SyncStageFile[] Runfiles);

// Expand only Bazel's declared paths. Never enumerate the action execroot:
// a local or standalone action may also see undeclared checkout files.
internal sealed class PreparedWorkspace : IDisposable
{
    private readonly string scratch = WorkspaceView.PhysicalPath(Directory.CreateTempSubdirectory("sync-prepare-").FullName);
    internal string Output { get; private set; } = "";
    internal HashSet<string> Sources { get; } = new(StringComparer.Ordinal);

    internal string[] Configure(string[] args)
    {
        if (args.Length < 7)
        {
            throw new ArgumentException("Expected sources, output, stage, inputs, mappings, SDK and projects");
        }
        var root = Directory.CreateDirectory(Path.Combine(scratch, "workspace")).FullName;
        var runfiles = Directory.CreateDirectory(Path.Combine(scratch, "runfiles")).FullName;
        if (args[2] != "-")
        {
            PreparedSync.Stage(args[2], scratch);
        }
        using (SyncProfile.Measure("declared-source-projection"))
        {
            var inferReferences = args.Skip(6).Contains("--infer-references");
            foreach (var line in File.ReadLines(args[0]))
            {
                var path = WorkspaceView.Safe(line);
                var membershipOnly = inferReferences && path.EndsWith(".cs", StringComparison.Ordinal);
                if (path is "graph.generated.json" or "graph.generated.bzl" || !Sources.Add(path) || (!membershipOnly && !File.Exists(path)))
                {
                    throw new InvalidDataException("Invalid declared sync source: " + path);
                }
                var target = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (membershipOnly)
                {
                    // Preserve SDK glob and Exists() behavior even outside a sandbox.
                    using var placeholder = File.Open(target, FileMode.CreateNew, FileAccess.Write);
                    continue;
                }
                // Restore and qualification still run only on private writable copies.
                if (OperatingSystem.IsWindows())
                {
                    SyncFiles.Copy(path, target);
                }
                else
                {
                    File.CreateSymbolicLink(target, Path.GetFullPath(path));
                }
            }
        }
        if (Sources.Count == 0)
        {
            throw new InvalidDataException("Missing declared sync sources");
        }
        Output = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
        var sdk = Path.GetFullPath(args[5]);
        var dotnetRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdk))!;
        Environment.SetEnvironmentVariable("DOTNET_ROOT", dotnetRoot);
        Environment.SetEnvironmentVariable("DOTNET_CLI_HOME", Path.Combine(scratch, "home"));
        if (OperatingSystem.IsWindows())
        {
            // NuGet probes machine settings even with an empty package feed.
            foreach (var variable in new[] { "PROGRAMFILES", "APPDATA", "LOCALAPPDATA", "USERPROFILE" })
            {
                Environment.SetEnvironmentVariable(variable, Directory.CreateDirectory(Path.Combine(scratch, variable)).FullName);
            }
        }
        Environment.SetEnvironmentVariable("PATH", dotnetRoot + Path.PathSeparator + (OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/usr/bin:/bin"));
        string[] mappings = args[4] == "-" ? [] : ["--mappings", Path.GetFullPath(args[4])];
        return [root, sdk, .. args[6..], .. mappings, "--inputs", Path.GetFullPath(args[3]), "--runfiles", runfiles];
    }

    public void Dispose() => Directory.Delete(scratch, recursive: true);
}

// Bazel owns cache identity. This tool stages only declared artifacts and publishes
// the resulting declarations. Bazel owns reuse of the preparation action.
internal static class PreparedSync
{
    internal static void Stage(string manifest, string destination)
    {
        using var profile = SyncProfile.Measure("declared-source-staging");
        var data = JsonSerializer.Deserialize<SyncStage>(File.ReadAllText(manifest), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException("Empty sync staging manifest");
        Copy(data.Sources, "workspace", false);
        Copy(data.Runfiles, "runfiles", true);

        void Copy(SyncStageFile[] files, string directory, bool links)
        {
            var root = Path.Combine(destination, directory);
            Directory.CreateDirectory(root);
            var paths = files.Select(file => WorkspaceView.Safe(file.Path)).ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (paths.Count != files.Length)
            {
                throw new InvalidDataException("Overlapping sync staging paths");
            }
            foreach (var path in paths)
            {
                for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                {
                    if (paths.Contains(parent.Replace('\\', '/')))
                    {
                        throw new InvalidDataException("Overlapping sync staging paths");
                    }
                }
            }
            foreach (var file in files)
            {
                var source = Path.GetFullPath(file.File);
                var target = Path.Combine(root, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (links && file.Tree && Directory.Exists(source))
                {
                    MaterializeTree(file, source, target);
                }
                else if (links && !file.Tree && Directory.Exists(source))
                {
                    Directory.CreateSymbolicLink(target, source);
                }
                else if (links && !file.Tree && File.Exists(source))
                {
                    File.CreateSymbolicLink(target, source);
                }
                else if (File.Exists(source))
                {
                    SyncFiles.Copy(source, target);
                }
                else
                {
                    throw new InvalidDataException("Missing or non-file sync source: " + file.Path);
                }
            }
        }
    }

    private static void MaterializeTree(SyncStageFile artifact, string source, string target)
    {
        string? projection = null;
        Copy(source, target);

        void Copy(string directory, string output)
        {
            Directory.CreateDirectory(output);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var destination = Path.Combine(output, Path.GetFileName(entry));
                if (Directory.Exists(entry))
                {
                    if (new DirectoryInfo(entry).LinkTarget is not null)
                    {
                        throw new InvalidDataException("Producer tree directory symlinks are unsupported: " + entry);
                    }
                    Copy(entry, destination);
                    continue;
                }
                var link = new FileInfo(entry).LinkTarget;
                if (link is not null)
                {
                    // A sandbox projection points one hop to the same declared
                    // artifact path in the real execroot. Authored links do not.
                    var original = Path.GetFullPath(link, directory);
                    var relative = Path.GetRelativePath(source, entry);
                    var suffix = Path.DirectorySeparatorChar + WorkspaceView.Safe(artifact.File).Replace('/', Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar + relative;
                    if (!original.EndsWith(suffix, StringComparison.Ordinal) || new FileInfo(original).LinkTarget is not null)
                    {
                        throw new InvalidDataException("Producer tree symlinks are unsupported: " + entry);
                    }
                    var root = original[..^(relative.Length + 1)];
                    if (projection is not null && projection != root)
                    {
                        throw new InvalidDataException("Inconsistent producer tree projection: " + entry);
                    }
                    projection = root;
                    for (var parent = Path.GetDirectoryName(original); parent is not null && parent.Length >= root.Length; parent = Path.GetDirectoryName(parent))
                    {
                        if (new DirectoryInfo(parent).LinkTarget is not null)
                        {
                            throw new InvalidDataException("Producer tree directory symlinks are unsupported: " + entry);
                        }
                    }
                }
                SyncFiles.Copy(entry, destination);
            }
        }
    }

    internal static void Publish(string[] args)
    {
        if (args.Length is < 2 or > 3 || args.Length == 3 && args[2] != "--check")
        {
            throw new ArgumentException("Prepared sync accepts only --check; change configuration in the Bazel target");
        }
        GraphGenerator.Publish(args[1], args.Length == 3,
            File.ReadAllText(Path.Combine(args[0], "graph.generated.json")),
            File.ReadAllText(Path.Combine(args[0], "graph.generated.bzl")));
    }
}
