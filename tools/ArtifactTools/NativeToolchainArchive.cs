using System.Formats.Tar;
using System.Runtime.Versioning;

namespace RulesMSBuild.ArtifactTools;

internal static class NativeToolchainArchive
{
    private const UnixFileMode DirMode755 = (UnixFileMode)0x1ed;

    [UnsupportedOSPlatform("windows")]
    internal static void Write(string root, string output)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using var stream = File.Create(output);
        using var writer = new TarWriter(stream, TarEntryFormat.Gnu);
        AddTree(writer, root, root);
    }

    internal static GnuTarEntry CreateEntry(TarEntryType type, string name, UnixFileMode mode) => new(type, name)
    {
        Uid = 0,
        Gid = 0,
        UserName = "",
        GroupName = "",
        // Omit optional GNU timestamps. Python tarfile reads these bytes as a
        // ustar path prefix, so even octal zero adds "00000000000/" to names.
        AccessTime = default,
        ChangeTime = default,
        ModificationTime = DateTimeOffset.UnixEpoch,
        Mode = mode
    };

    [UnsupportedOSPlatform("windows")]
    private static void AddTree(TarWriter writer, string root, string directory)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
        {
            var name = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            var info = new FileInfo(path);
            var link = info.LinkTarget;
            var isDirectory = link is null && Directory.Exists(path);
            var entry = CreateEntry(
                link is not null ? TarEntryType.SymbolicLink : isDirectory ? TarEntryType.Directory : TarEntryType.RegularFile,
                name,
                link is not null ? (UnixFileMode)0x1ff : isDirectory ? DirMode755 : File.GetUnixFileMode(path));
            if (link is not null)
            {
                entry.LinkName = link;
                writer.WriteEntry(entry);
            }
            else if (isDirectory)
            {
                writer.WriteEntry(entry);
                AddTree(writer, root, path);
            }
            else
            {
                using var data = File.OpenRead(path);
                entry.DataStream = data;
                writer.WriteEntry(entry);
            }
        }
    }
}
