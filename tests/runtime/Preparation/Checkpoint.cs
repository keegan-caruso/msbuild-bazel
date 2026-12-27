using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using static System.IO.Path;

[UnsupportedOSPlatform("windows")]
internal static partial class Preparation
{
    static readonly string[] Auxiliary = ["app", "runtime", "suite-probe", "suite-host", "suite-settings-tool", "suite-runner",
        "native", "native_support", "host", "crypto", "compression", ".package-source"];
    const UnixFileMode Permissions = (UnixFileMode)0x1ff;

    static HashSet<string> WorkspaceInputs(string root)
    {
        var contract = Read(Combine(root, "graph.generated.json"));
        var nodes = VariantsOfGraph(contract).ToArray();
        Require(nodes.Length == 543 && nodes.Count(Compiles) == 481 &&
            Read(Combine(root, "suite.json"))["tests"]!.AsArray().Count == 8, "Unexpected demo graph or test membership");
        var inputs = Inputs(contract, nodes);
        inputs.UnionWith(["BUILD.bazel", "MODULE.bazel", "MODULE.bazel.lock", "graph.generated.bzl", "graph.generated.json",
            "nuget.lock.json", "mappings.json", "application.json", "suite.json", "runtime_test_settings.bzl"]);
        foreach (var folder in Auxiliary)
        {
            var directory = Combine(root, folder);
            if (Directory.Exists(directory))
                foreach (string path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                    inputs.Add(Relative(root, path));
        }
        foreach (string name in inputs)
        {
            var parts = name.Split('/');
            if (Auxiliary.Contains(parts[0]))
                Require(!parts.Skip(1).Any(p => p is "bin" or "obj" or ".cache" or ".tools"), "Generated auxiliary output: " + name);
            Require(!parts[0].StartsWith("bazel-") && parts[0] is not (".nuget" or ".graph-tools" or ".tools" or ".cache"),
                "Unexpected build output: " + name);
            CheckedInput(root, name);
        }
        return inputs;
    }

    static IEnumerable<(string Name, string Identity)> FileIdentities(string root, IEnumerable<string> names)
    {
        // Identify hardlinks by device and inode. Query in batches to bound argv size.
        foreach (var batch in names.Chunk(128))
        {
            var ids = Run("stat", [OperatingSystem.IsMacOS() ? "-f" : "-c", "%d:%i", .. batch.Select(name => Combine(root, name))])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Require(ids.Length == batch.Length, "Missing source file identity");
            for (int index = 0; index < batch.Length; index++)
                yield return (batch[index], ids[index]);
        }
    }

    record InputFile(string sha256, int mode);

    static string Pack(string root, string archive)
    {
        var files = new Dictionary<string, InputFile>();
        var inputs = WorkspaceInputs(root);
        using (var gzip = new GZipStream(File.Open(archive, FileMode.CreateNew), CompressionLevel.Optimal))
        using (var writer = new TarWriter(gzip))
        {
            var originals = new Dictionary<string, string>();
            foreach (var (name, id) in FileIdentities(root, inputs.Order(StringComparer.Ordinal)))
            {
                string path = Combine(root, name);
                originals.TryGetValue(id, out var original);
                var file = original == null ? new InputFile(Digest(path), (int)(File.GetUnixFileMode(path) & Permissions)) : files[original];
                files.Add(name, file);
                var entry = new PaxTarEntry(original == null ? TarEntryType.RegularFile : TarEntryType.HardLink, "workspace/" + name)
                {
                    Mode = (UnixFileMode)file.mode, ModificationTime = DateTimeOffset.UnixEpoch,
                };
                if (original == null)
                {
                    originals.Add(id, name);
                    using var stream = File.OpenRead(path);
                    entry.DataStream = stream;
                    writer.WriteEntry(entry);
                }
                else
                {
                    entry.LinkName = "workspace/" + original;
                    writer.WriteEntry(entry);
                }
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, commit = Commit, files }, Pretty);
            using var data = new MemoryStream(bytes);
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "manifest.json")
            {
                Mode = (UnixFileMode)0x1a4, DataStream = data, ModificationTime = DateTimeOffset.UnixEpoch,
            });
        }
        return Digest(archive);
    }

    static string Unpack(string archive, string expected, string destination)
    {
        Require(Digest(archive) == expected, "Prepared input archive digest differs");
        Require(!Directory.Exists(destination), "Expected a fresh destination");
        Directory.CreateDirectory(destination);
        var seen = new HashSet<string>();
        using (var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress))
        using (var reader = new TarReader(gzip))
        {
            while (reader.GetNextEntry() is { } member)
            {
                var name = member.Name.TrimEnd('/');
                Require((name == "manifest.json" || name.StartsWith("workspace/")) &&
                    !name.Split('/').Any(part => part is "." or ".." or "") && seen.Add(name), "Unsafe archive entry: " + name);
                string path = Combine(destination, name);
                Directory.CreateDirectory(GetDirectoryName(path)!);
                switch (member.EntryType)
                {
                    case TarEntryType.Directory:
                        Directory.CreateDirectory(path);
                        break;
                    case TarEntryType.HardLink:
                        Require(member.LinkName.StartsWith("workspace/") && seen.Contains(member.LinkName), "Unsafe archive hardlink");
                        File.CreateHardLink(path, Combine(destination, member.LinkName));
                        break;
                    case TarEntryType.RegularFile:
                    case TarEntryType.V7RegularFile:
                        using (var output = File.Open(path, FileMode.CreateNew))
                            member.DataStream?.CopyTo(output);
                        File.SetUnixFileMode(path, member.Mode & Permissions);
                        break;
                    default:
                        throw new InvalidDataException("Unsupported archive entry: " + name);
                }
            }
        }

        var manifest = Read(Combine(destination, "manifest.json"));
        Require((int?)manifest["version"] == 1 && (string?)manifest["commit"] == Commit, "Unexpected input manifest");
        var root = Combine(destination, "workspace");
        var actual = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(path => Relative(root, path)).ToHashSet();
        var files = manifest["files"]!.AsObject();
        Require(actual.SetEquals(files.Select(pair => pair.Key)), "Prepared input membership differs");
        foreach (var (name, record) in files)
        {
            var path = CheckedInput(root, name);
            Require(Digest(path) == (string?)record!["sha256"] && (int)(File.GetUnixFileMode(path) & Permissions) == (int?)record["mode"],
                "Prepared input changed: " + name);
        }
        Require(WorkspaceInputs(root).SetEquals(actual), "Unexpected files in the input checkpoint");
        var module = Combine(root, "MODULE.bazel");
        var text = File.ReadAllText(module);
        var pattern = new Regex("local_path_override\\(module_name=\"rules_msbuild\",path=\"[^\"]+\"\\)");
        Require(pattern.Count(text) == 1, "Expected a single local_path_override");
        File.WriteAllText(module, pattern.Replace(text, _ => $"local_path_override(module_name=\"rules_msbuild\",path={JsonSerializer.Serialize(Root)})"));
        return root;
    }
}
