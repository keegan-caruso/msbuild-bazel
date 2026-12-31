using System.Formats.Tar;
using System.Runtime.Versioning;
using System.Text;

namespace RulesMSBuild.ArtifactTools;

internal sealed record NativeToolchainArchiveExtras(
    Dictionary<string, string>? Symlinks = null,
    string[]? EmptyDirs = null,
    Dictionary<string, string>? Files = null,
    string? CaCertificatesBundle = null)
{
    internal bool HasAny =>
        Symlinks is { Count: > 0 } ||
        EmptyDirs is { Length: > 0 } ||
        Files is { Count: > 0 } ||
        !string.IsNullOrEmpty(CaCertificatesBundle);
}

internal static class NativeToolchainArchive
{
    private const UnixFileMode DirMode755 = (UnixFileMode)0x1ed;
    private const UnixFileMode FileMode644 = (UnixFileMode)0x1a4;

    [UnsupportedOSPlatform("windows")]
    internal static void Write(string root, string output, NativeToolchainArchiveExtras? extras = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using var stream = File.Create(output);
        using var writer = new TarWriter(stream, TarEntryFormat.Gnu);
        var archive = new ArchiveWriter(writer, root);
        archive.AddTree(root);
        if (extras is { HasAny: true })
        {
            archive.AddDirectories(extras.EmptyDirs ?? []);
            archive.AddFiles(extras);
            archive.AddLinks(extras.Symlinks ?? []);
        }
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
    private sealed class ArchiveWriter(TarWriter writer, string root)
    {
        private readonly HashSet<string> emitted = new(StringComparer.Ordinal);
        private readonly HashSet<string> emittedDirs = new(StringComparer.Ordinal);

        private void EnsureParentDirs(string path)
        {
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
            {
                var parent = path[..slash];
                if (emittedDirs.Contains(parent))
                {
                    continue;
                }
                if (!emitted.Add(parent))
                {
                    throw new InvalidDataException("Archive extra conflicts with non-directory entry: " + parent);
                }
                emittedDirs.Add(parent);
                writer.WriteEntry(CreateEntry(TarEntryType.Directory, parent, DirMode755));
            }
        }

        internal void AddTree(string directory)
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
                emitted.Add(name);
                if (link is not null)
                {
                    entry.LinkName = link;
                    writer.WriteEntry(entry);
                }
                else if (isDirectory)
                {
                    emittedDirs.Add(name);
                    writer.WriteEntry(entry);
                    AddTree(path);
                }
                else
                {
                    using var data = File.OpenRead(path);
                    entry.DataStream = data;
                    writer.WriteEntry(entry);
                }
            }
        }

        internal void AddDirectories(string[] directories)
        {
            foreach (var rawDir in directories.Order(StringComparer.Ordinal))
            {
                var dir = Staging.Safe(rawDir);
                EnsureParentDirs(dir);
                if (emittedDirs.Contains(dir))
                {
                    continue;
                }
                if (!emitted.Add(dir))
                {
                    throw new InvalidDataException("Duplicate archive directory: " + dir);
                }
                emittedDirs.Add(dir);
                writer.WriteEntry(CreateEntry(TarEntryType.Directory, dir, DirMode755));
            }
        }

        internal void AddFiles(NativeToolchainArchiveExtras extras)
        {
            var synthesized = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var (rawPath, content) in extras.Files ?? [])
            {
                var name = Staging.Safe(rawPath);
                if (!synthesized.TryAdd(name, Encoding.UTF8.GetBytes(content)))
                {
                    throw new InvalidDataException("Duplicate archive file: " + name);
                }
            }
            if (extras.CaCertificatesBundle is { Length: > 0 } rawBundle)
            {
                var bundleName = Staging.Safe(rawBundle);
                if (!synthesized.TryAdd(bundleName, CollectCaCertificates(root)))
                {
                    throw new InvalidDataException("Duplicate archive file: " + bundleName);
                }
            }
            foreach (var (name, bytes) in synthesized)
            {
                EnsureParentDirs(name);
                if (!emitted.Add(name))
                {
                    throw new InvalidDataException("Duplicate archive file: " + name);
                }
                var entry = CreateEntry(TarEntryType.RegularFile, name, FileMode644);
                using var data = new MemoryStream(bytes, writable: false);
                entry.DataStream = data;
                writer.WriteEntry(entry);
            }
        }

        internal void AddLinks(Dictionary<string, string> links)
        {
            foreach (var (rawPath, target) in links.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var name = Staging.Safe(rawPath);
                if (string.IsNullOrEmpty(target) || target.StartsWith('/') || target.IndexOfAny(['\0', '\r', '\n']) >= 0)
                {
                    throw new InvalidDataException("Unsafe archive symlink target: " + name);
                }
                var resolvedTarget = Path.GetRelativePath(
                    "/__pkgroot__",
                    Path.GetFullPath(Path.Combine("/__pkgroot__", Path.GetDirectoryName(name) ?? "", target))).Replace(Path.DirectorySeparatorChar, '/');
                if (resolvedTarget is ".." || resolvedTarget.StartsWith("../", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Archive symlink escapes root: " + name);
                }
                EnsureParentDirs(name);
                if (!emitted.Add(name))
                {
                    throw new InvalidDataException("Duplicate archive symlink: " + name);
                }
                var entry = CreateEntry(TarEntryType.SymbolicLink, name, (UnixFileMode)0x1ff);
                entry.LinkName = target;
                writer.WriteEntry(entry);
            }
        }
    }

    internal static string ResolveContainedLink(string physicalRoot, string path)
    {
        var physical = PathResolution.RealPath(path);
        var relative = Path.GetRelativePath(physicalRoot, physical);
        if (relative is ".." || relative.StartsWith("../", StringComparison.Ordinal) || !Path.Exists(physical))
        {
            throw new InvalidDataException("Native toolchain link escapes or is dangling: " + path);
        }
        return physical;
    }

    private static byte[] CollectCaCertificates(string root)
    {
        var fullRoot = PathResolution.RealPath(root);
        var certsRoot = Path.Combine(fullRoot, "usr", "share", "ca-certificates");
        if (!Directory.Exists(certsRoot))
        {
            throw new InvalidDataException("Missing CA certificates directory: usr/share/ca-certificates");
        }
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var ancestors = new HashSet<string>(StringComparer.Ordinal);

        void Walk(string physical, string prefix)
        {
            if (!ancestors.Add(physical))
            {
                throw new InvalidDataException("Cyclic CA certificate directory: " + physical);
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(physical).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(entry);
                var logical = prefix.Length == 0 ? name : prefix + "/" + name;
                var target = ResolveContainedLink(fullRoot, entry);
                if (Directory.Exists(target))
                {
                    Walk(target, logical);
                }
                else if (File.Exists(target) && name.EndsWith(".crt", StringComparison.Ordinal))
                {
                    files[logical] = target;
                }
            }
            ancestors.Remove(physical);
        }

        Walk(ResolveContainedLink(fullRoot, certsRoot), "");
        using var bundle = new MemoryStream();
        foreach (var path in files.Values)
        {
            using var cert = File.OpenRead(path);
            cert.CopyTo(bundle);
            if (bundle.Length > 0 && bundle.GetBuffer()[bundle.Length - 1] != (byte)'\n')
            {
                bundle.WriteByte((byte)'\n');
            }
        }
        if (bundle.Length == 0)
        {
            throw new InvalidDataException("CA certificate bundle is empty");
        }
        return bundle.ToArray();
    }
}
