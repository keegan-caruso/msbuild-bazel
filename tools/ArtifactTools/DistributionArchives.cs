using System.CommandLine;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;

namespace RulesMSBuild.ArtifactTools;

internal static partial class DistributionArchives
{
    private const UnixFileMode ReadOnly = (UnixFileMode)0x16d; // 0555
    private sealed record Member(string Name, UnixFileMode Mode, TarEntryType Type, string? Link = null);

    internal static void AddCommands(RootCommand root)
    {
        foreach (var operation in new[] { "runtime-archive", "runtime-inventory", "sdk-archive" })
        {
            var command = CliHost.CreateCommand(operation, "Package a declared .NET layout or write its file inventory.");
            var layout = new Argument<string>("layout");
            var output = new Argument<string>("output");
            var modes = new Argument<string>("modes");
            command.Add(layout);
            command.Add(output);
            if (operation == "sdk-archive")
            {
                command.Add(modes);
            }
            command.SetAction(result =>
            {
                if (OperatingSystem.IsWindows())
                {
                    throw new PlatformNotSupportedException("Distribution packaging requires Unix file modes");
                }
                var source = result.GetRequiredValue(layout);
                var destination = result.GetRequiredValue(output);
                if (operation == "runtime-inventory")
                {
                    Inventory(source, destination);
                }
                else
                {
                    var members = operation == "sdk-archive" ? Installer(result.GetRequiredValue(modes)) : Runtime(source);
                    Archive(source, destination, members);
                }
                return 0;
            });
            root.Add(command);
        }
    }

    // Bazel may replace every input with a sandbox link and omit empty directories.
    // Only the installer's manifest identifies the original links, directories and modes.
    private static IEnumerable<Member> Installer(string modes)
    {
        var members = new Dictionary<string, Member>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(modes))
        {
            if (line.Split('\t') is not [var path, var octal, var link, var kind])
            {
                throw new InvalidDataException("Malformed SDK installer metadata");
            }
            Staging.Safe(path);
            var type = kind switch
            {
                "f" when link.Length == 0 => TarEntryType.RegularFile,
                "d" when link.Length == 0 => TarEntryType.Directory,
                "l" when link.Length > 0 => TarEntryType.SymbolicLink,
                _ => throw new InvalidDataException("Invalid SDK member type: " + path),
            };
            var mode = Convert.ToInt32(octal, 8);
            if (mode is < 0 or > 0x1ff || !members.TryAdd(path, new Member(path, (UnixFileMode)mode, type, link)))
            {
                throw new InvalidDataException("Invalid SDK mode or duplicate member: " + path);
            }
        }
        yield return new Member(".", (UnixFileMode)0x1ed, TarEntryType.Directory);
        foreach (var member in members.Values)
        {
            var parent = Path.GetDirectoryName(member.Name)!;
            if (parent.Length != 0 && members.GetValueOrDefault(parent)?.Type != TarEntryType.Directory)
            {
                throw new InvalidDataException("Invalid SDK parent directory: " + member.Name);
            }
            if (member.Type == TarEntryType.SymbolicLink)
            {
                var link = member.Link!;
                var target = parent;
                foreach (var part in link.Split('/'))
                {
                    if (part.Length == 0 || part.Contains('\\') || part == ".." && target.Length == 0 ||
                        target.Length != 0 && members.GetValueOrDefault(target)?.Type != TarEntryType.Directory)
                    {
                        throw new InvalidDataException("Unsafe SDK link target: " + member.Name);
                    }
                    target = part switch
                    {
                        ".." => Path.GetDirectoryName(target)!,
                        "." => target,
                        _ => Path.Combine(target, part),
                    };
                }
                if (!members.ContainsKey(target))
                {
                    throw new InvalidDataException("Missing SDK link target: " + member.Name);
                }
            }
            yield return member;
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static IEnumerable<Member> Runtime(string layout)
    {
        // The runtime layout contains ordinary files. Follow sandbox links and
        // remove write bits from both files and directories for distribution.
        yield return new Member(".", ReadOnly, TarEntryType.Directory);
        foreach (var path in Directory.EnumerateFileSystemEntries(layout, "*", SearchOption.AllDirectories))
        {
            var name = Staging.Safe(Path.GetRelativePath(layout, path));
            if (Directory.Exists(path))
            {
                yield return new Member(name, ReadOnly, TarEntryType.Directory);
            }
            else
            {
                yield return new Member(name, File.GetUnixFileMode(path) & ReadOnly, TarEntryType.RegularFile);
            }
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void Inventory(string layout, string output)
    {
        // Compare independently against the input tree, including its original
        // modes. Keep the existing two-section inventory consumed by Check.dll.
        var files = Directory.EnumerateFiles(layout, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => (Path: path, Name: Staging.Safe(Path.GetRelativePath(layout, path)))).ToArray();
        using var writer = File.CreateText(output);
        var modes = files.Select(file => $"{Convert.ToString((int)File.GetUnixFileMode(file.Path), 8)} {file.Name}");
        foreach (var mode in modes.Order(StringComparer.Ordinal))
        {
            writer.WriteLine(mode);
        }
        foreach (var file in files)
        {
            writer.WriteLine($"{FileDigests.Sha256Lower(file.Path)}  ./{file.Name}");
        }
    }

    private static void Archive(string layout, string output, IEnumerable<Member> members)
    {
        using var gzip = new GZipStream(File.Create(output), CompressionLevel.Optimal);
        using var writer = new TarWriter(gzip, TarEntryFormat.Gnu);
        // GNU tar restores directory timestamps when it first leaves a subtree.
        // Keep sdk/* beside sdk, ahead of similarly named siblings such as sdk-manifests.
        foreach (var member in members.OrderBy(item => item.Name.Replace('/', '\0'), StringComparer.Ordinal))
        {
            var entry = NativeToolchainArchive.CreateEntry(member.Type, member.Name, member.Mode);
            using var data = member.Type == TarEntryType.RegularFile ? File.OpenRead(Path.Combine(layout, member.Name)) : null;
            if (data is not null)
            {
                entry.DataStream = data;
            }
            else if (member.Type == TarEntryType.SymbolicLink)
            {
                entry.LinkName = member.Link!;
            }
            writer.WriteEntry(entry);
        }
    }
}
