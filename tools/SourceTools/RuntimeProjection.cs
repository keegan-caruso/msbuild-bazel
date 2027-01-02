using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using static RulesMSBuild.SourceTools.Staging;

namespace RulesMSBuild.SourceTools;

// Materialize only authored files from the validated managed source closure.
internal sealed record RuntimeProjection(JsonObject Contract, string[] Restore, string[] Build)
{
    internal static string ExtractArchive(string archive, string revision, string destination)
    {
        if (revision.Length == 0 || revision.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
        {
            throw new InvalidDataException("Expected a simple runtime source revision");
        }
        var root = Path.Combine(destination, "runtime-" + revision);
        using var input = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
        TarFile.ExtractToDirectory(input, destination, false);
        return root;
    }

    internal static RuntimeProjection Create(string source, string version, JsonObject contract)
    {
        var properties = contract["Properties"]!;
        if (contract["SdkVersion"]?.GetValue<string>() is not ("11.0.100" or "11.0.101") ||
            properties["TargetArchitecture"]?.GetValue<string>() is not ("arm64" or "x64") ||
            properties["TargetOS"]?.GetValue<string>() != "linux" || contract["Restore"] is not JsonObject restore)
        {
            throw new InvalidDataException("Expected a prepared Linux ARM64 or x64 runtime graph with SDK 11.0.100 or 11.0.101");
        }
        var projects = contract["Projects"]!.AsObject();
        var shared = contract["SharedInputs"]!.Deserialize<string[]>()!;
        var restoreInputs = restore["Inputs"]!.Deserialize<string[]>()!;
        var inputs = new HashSet<string>(shared, StringComparer.Ordinal);
        foreach (var project in projects.Select(pair => pair.Value!))
        {
            IncludeInputs(project);
            foreach (var configuration in project["Configurations"]?.AsArray() ?? [])
            {
                IncludeInputs(configuration!);
            }
        }
        void IncludeInputs(JsonNode declaration)
        {
            if (declaration["CompileGlobs"] is JsonArray { Count: > 0 })
            {
                throw new InvalidDataException("Runtime source projection requires exact, declared source files");
            }
            inputs.UnionWith(declaration["Inputs"]!.Deserialize<string[]>()!);
        }
        if (version == "11.0.1")
        {
            // XliffTasks and ApiCompat read these after compilation in .NET 11.
            var extra = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (project, _) in projects)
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
            restoreInputs = Include(restoreInputs);
            contract["SharedInputs"] = JsonSerializer.SerializeToNode(Include(shared));
            restore["Inputs"] = JsonSerializer.SerializeToNode(restoreInputs);
        }
        inputs.UnionWith(restoreInputs);
        return new(contract, restoreInputs, inputs.Order(StringComparer.Ordinal).ToArray());
    }

    internal void ValidateScope()
    {
        if (Contract["InputTrees"] is JsonObject { Count: > 0 } || Contract["InputDirectories"] is JsonArray { Count: > 0 } ||
            Contract["DefinitionDigests"] is not JsonObject definitions || definitions.Select(pair => pair.Key).Except(Restore, StringComparer.Ordinal).Any())
        {
            throw new InvalidDataException("Runtime source projection requires exact, declared source files and Restore definitions");
        }
    }

    internal static void CopyFileBytes(string source, string destination, bool overwrite = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        if (overwrite)
        {
            // Replace an archive link itself, never write through to its target.
            File.Delete(destination);
        }
        File.Copy(source, destination);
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
            CopyFileBytes(file, Path.Combine(destination, Safe(relative)));
        }
    }

    internal void Stage(string source, string[] restoreRoots, string[] buildRoots,
        IReadOnlyDictionary<string, string> trees, IReadOnlyDictionary<string, string> rootFiles)
    {
        if (!rootFiles.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(buildRoots))
        {
            throw new InvalidDataException("Expected one projected output for every runtime root file");
        }
        foreach (var tree in trees.Values)
        {
            Directory.CreateDirectory(tree);
        }
        StageTrees("restore", Restore, restoreRoots);
        StageTrees("build", Build, buildRoots);
        foreach (var (path, output) in rootFiles)
        {
            Copy(path, output);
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
                if (!target.Exists || !target.FullName.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Runtime source link must resolve inside the archive: " + path);
                }
                input = target.FullName;
            }
            CopyFileBytes(input, output);
        }
    }
}
