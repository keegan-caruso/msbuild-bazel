using System.Formats.Tar;
using System.IO.Compression;

namespace RulesMSBuild.ProjectSync;

// Materialize only authored files from the validated managed source closure.
internal sealed record RuntimeProjection(GraphContract Contract, string[] Restore, string[] Build)
{
    internal static string ExtractArchive(string archive, string revision, string destination)
    {
        if (!RelativePathComponents.IsSimpleAsciiName(revision))
        {
            throw new InvalidDataException("Expected a simple runtime source revision");
        }
        var root = Path.Combine(destination, "runtime-" + revision);
        using var input = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
        TarFile.ExtractToDirectory(input, destination, false);
        return root;
    }

    internal static RuntimeProjection Create(string source, string version, GraphContract contract)
    {
        if (contract.SdkVersion is not ("11.0.100" or "11.0.101") || contract.Properties["TargetArchitecture"] != "arm64" ||
            contract.Properties["TargetOS"] != "linux" || contract.Restore is not { } restore)
        {
            throw new InvalidDataException("Expected a prepared Linux ARM64 runtime graph with SDK 11.0.100 or 11.0.101");
        }
        var inputs = contract.Projects.Values.SelectMany(project => project.AllInputs()).ToHashSet(StringComparer.Ordinal);
        inputs.UnionWith(contract.SharedInputs);
        if (version == "11.0.0")
        {
            // XliffTasks and ApiCompat read these after compilation in .NET 11.
            var extra = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var project in contract.Projects.Keys)
            {
                var directory = Path.GetDirectoryName(Safe(project))!;
                var suppression = directory + "/CompatibilitySuppressions.xml";
                if (File.Exists(Path.Combine(source, suppression)))
                {
                    extra.Add(suppression);
                }
                var resources = Path.Combine(source, directory, "Resources/xlf");
                if (Directory.Exists(resources))
                {
                    extra.UnionWith(Directory.EnumerateFiles(resources, "*.xlf").Select(file => Path.GetRelativePath(source, file)));
                }
            }
            extra.ExceptWith(inputs);
            if (extra.Count != 22)
            {
                throw new InvalidDataException("Recheck pinned source translations and compatibility suppressions");
            }
            string[] Include(string[] paths) => paths.Union(extra).Order(StringComparer.Ordinal).ToArray();
            restore = restore with
            {
                Inputs = Include(restore.Inputs)
            };
            contract = contract with
            {
                SharedInputs = Include(contract.SharedInputs),
                Restore = restore
            };
        }
        inputs.UnionWith(restore.Inputs);
        return new(contract, restore.Inputs, inputs.Order(StringComparer.Ordinal).ToArray());
    }

    internal void ValidateScope()
    {
        if (Contract.InputTrees is { Count: > 0 } || Contract.InputDirectories is { Length: > 0 } ||
            Contract.Projects.Values.Any(project => project.AllCompileGlobs().Any()) ||
            Contract.DefinitionDigests?.Keys.Except(Restore, StringComparer.Ordinal).Any() != false)
        {
            throw new InvalidDataException("Runtime source projection requires exact, declared source files and Restore definitions");
        }
    }

    internal static HashSet<string> MaterializeBuild(string destination, IReadOnlyDictionary<string, string> trees,
        IReadOnlyDictionary<string, string> rootFiles, string configName, string config)
    {
        if (trees.Count != 2 || !trees.ContainsKey("src") || !trees.ContainsKey("eng"))
        {
            throw new InvalidDataException("Projected runtime Build requires exactly the src and eng trees");
        }
        Directory.CreateDirectory(destination);
        var files = new HashSet<string>(StringComparer.Ordinal);
        CopyFile(config, configName);
        foreach (var (path, file) in rootFiles)
        {
            if (path.Contains('/'))
            {
                throw new InvalidDataException("Expected a projected runtime root file: " + path);
            }
            CopyFile(file, path);
            files.Add(path);
        }
        foreach (var (path, tree) in trees)
        {
            CopyTree(tree, path);
        }
        return files;

        void CopyTree(string source, string relative)
        {
            Directory.CreateDirectory(Path.Combine(destination, Safe(relative)));
            foreach (var entry in Directory.EnumerateFileSystemEntries(source))
            {
                var path = relative + "/" + Path.GetFileName(entry);
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new InvalidDataException("Projected runtime input must not contain directory links: " + path);
                    }
                    CopyTree(entry, path);
                }
                else
                {
                    CopyFile(entry, path);
                    files.Add(path);
                }
            }
        }

        void CopyFile(string input, string relative)
        {
            // Bazel may present declared files and tree members as sandbox
            // links. Copy the file bytes and never link into the writable view.
            var file = File.ResolveLinkTarget(input, returnFinalTarget: true)?.FullName ?? input;
            if (!File.Exists(file))
            {
                throw new InvalidDataException("Missing or invalid projected runtime file: " + relative);
            }
            SyncFiles.Copy(file, Path.Combine(destination, Safe(relative)));
        }
    }

    internal void Stage(string source, string[] restoreRoots, string[] buildRoots,
        IReadOnlyDictionary<string, string> trees, IReadOnlyDictionary<string, string>? rootFiles = null)
    {
        if (rootFiles is not null && !rootFiles.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(buildRoots))
        {
            throw new InvalidDataException("Expected one projected output for every runtime root file");
        }
        using (SyncProfile.Measure("runtime-input-materialization"))
        {
            foreach (var tree in trees.Values)
            {
                Directory.CreateDirectory(tree);
            }
            StageTrees("restore", Restore, restoreRoots);
            StageTrees("build", Build, buildRoots);
            if (rootFiles is not null)
            {
                foreach (var (path, output) in rootFiles)
                {
                    Copy(path, output);
                }
            }
        }

        void StageTrees(string stage, string[] paths, string[] roots)
        {
            if (!paths.Where(path => !path.Contains('/')).ToHashSet(StringComparer.Ordinal).SetEquals(roots))
            {
                throw new InvalidDataException("Runtime root inputs changed for " + stage);
            }
            foreach (var path in paths.Except(roots, StringComparer.Ordinal))
            {
                var parts = Safe(path).Split('/', 2);
                if (!trees.TryGetValue(stage + "/" + parts[0], out var target))
                {
                    throw new InvalidDataException("Runtime input is outside declared " + stage + " trees: " + path);
                }
                Copy(path, Path.Combine(target, parts[1]));
            }
        }

        void Copy(string path, string output)
        {
            var input = Path.Combine(source, Safe(path));
            if (File.ResolveLinkTarget(input, returnFinalTarget: true) is { } target)
            {
                if (!target.Exists || !RelativePathComponents.IsSafeRelative(Path.GetRelativePath(source, target.FullName)))
                {
                    throw new InvalidDataException("Runtime source link must resolve inside the archive: " + path);
                }
                input = target.FullName;
            }
            SyncFiles.Copy(input, output);
        }
    }

    private static string Safe(string path) => RelativePathComponents.IsSafeRelative(path) ? path :
        throw new InvalidDataException("Expected a safe relative runtime input path: " + path);
}
