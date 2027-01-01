using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;

namespace RulesMSBuild.ArtifactTools;

internal static class SourceSdkArchives
{
    // ZIP and NuGet cannot represent timestamps before 1980.
    private static readonly DateTimeOffset Epoch = DateTimeOffset.FromUnixTimeSeconds(315532800);
    private const UnixFileMode FileMode644 = (UnixFileMode)0x1a4;

    internal static void Prepare(string source, string rc, string raw, string script, string pin,
        string sources, string bootstrap, bool splitSources, string[] replacements)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(pin));
        var expected = document.RootElement.GetProperty("portableBootstrap").GetProperty("inventorySha256").GetString();
        using (var writer = new TarWriter(File.Create(bootstrap), TarEntryFormat.Gnu))
        {
            // Release the package spool before expanding the much larger VMR.
            using var packages = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite,
                FileShare.None, 65536, FileOptions.DeleteOnClose);
            WritePackages(packages, raw, replacements, expected);
            packages.Position = 0;
            Repack(writer, rc, ".dotnet/");
            writer.WriteEntry(Entry("prereqs/packages/archive/Private.SourceBuilt.Artifacts.Bootstrap.tar.gz", packages));
        }
        using (var writer = new TarWriter(File.Create(sources), TarEntryFormat.Gnu))
        {
            Repack(writer, source, "", splitSources ? Path.GetDirectoryName(sources) : null);
            using var build = File.OpenRead(script);
            writer.WriteEntry(Entry("build-native.sh", build));
        }
    }

    private static GnuTarEntry Entry(string name, Stream? data, TarEntryType type = TarEntryType.RegularFile)
    {
        var entry = NativeToolchainArchive.CreateEntry(type, name, FileMode644);
        entry.ModificationTime = Epoch;
        if (data != null)
        {
            entry.DataStream = data;
        }
        return entry;
    }

    private static IEnumerable<TarEntry> Read(string archive)
    {
        using var zip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
        using var tar = new TarReader(zip);
        while (tar.GetNextEntry() is { } item)
        {
            yield return item;
        }
    }

    internal static string Member(TarEntry entry)
    {
        var name = entry.Name;
        if (name.StartsWith("./", StringComparison.Ordinal))
        {
            name = name[2..];
        }
        if (entry.EntryType == TarEntryType.Directory)
        {
            name = name.TrimEnd('/');
            if (entry.Name is "." or "./")
            {
                return "";
            }
        }
        return Staging.Safe(name);
    }

    private static void Repack(TarWriter writer, string archive, string prefix, string? parts = null)
    {
        TarWriter? Part(string name) => parts == null ? null :
            new TarWriter(File.Create(Path.Combine(parts, name + ".tar")), TarEntryFormat.Gnu);

        using var runtime = Part("runtime");
        using var compiler = Part("compiler");
        using var aspnet = Part("aspnetcore");
        using var desktop = Part("windowsdesktop");
        using var fsharp = Part("fsharp");

        // Keep repository metadata, Arcade and SDK packaging targets available
        // to every stage. Validate all members together, before partitioning.
        TarWriter Destination(string name)
        {
            if (parts == null || !name.StartsWith("src/", StringComparison.Ordinal))
            {
                return writer;
            }
            return name.Split('/', 4) switch
            {
                [_, "runtime" or "source-build-assets", "src", ..] => runtime!,
                [_, "aspnetcore", "src", ..] => aspnet!,
                [_, "windowsdesktop", "src", ..] => desktop!,
                [_, "roslyn" or "diagnostics" or "msbuild" or "nuget-client" or "vstest"
                    or "winforms" or "wpf", "src", ..] => compiler!,
                [_, "fsharp", "src" or "tests" or "vsintegration", ..] => fsharp!,
                _ => writer,
            };
        }

        var names = new HashSet<string>(StringComparer.Ordinal) { "build-native.sh" };
        var links = new HashSet<string>(StringComparer.Ordinal);
        string? root = null;
        foreach (var item in Read(archive))
        {
            if (item.EntryType == TarEntryType.GlobalExtendedAttributes)
            {
                continue;
            }
            var name = Member(item);
            if (name.Length == 0)
            {
                continue;
            }
            if (prefix.Length == 0)
            {
                // The VMR has a single release directory. The RC SDK is already flat.
                var split = name.IndexOf('/');
                root ??= split < 0 ? name : name[..split];
                if (name == root && item.EntryType == TarEntryType.Directory)
                {
                    continue;
                }
                if (split != root.Length || !name.StartsWith(root, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Unexpected source root: " + name);
                }
                name = name[(split + 1)..];
            }
            name = prefix + name;
            if (!names.Add(name))
            {
                throw new InvalidDataException("Duplicate SDK member: " + name);
            }
            var type = item.EntryType == TarEntryType.V7RegularFile ? TarEntryType.RegularFile : item.EntryType;
            if (type is not (TarEntryType.RegularFile or TarEntryType.Directory or TarEntryType.SymbolicLink))
            {
                throw new InvalidDataException("Unsupported SDK member: " + name);
            }
            var entry = Entry(name, item.DataStream, type);
            // GNU tar applies the worker's 022 umask only for non-root users.
            // Apply it before extraction so copied VMR files keep identical modes.
            entry.Mode = item.Mode & (UnixFileMode)(type == TarEntryType.SymbolicLink ? 0x1ff : 0x1ed);
            if (type == TarEntryType.SymbolicLink)
            {
                var target = Path.GetFullPath(item.LinkName, Path.Combine("/archive", Path.GetDirectoryName(name)!));
                if (Path.IsPathRooted(item.LinkName) || !target.StartsWith("/archive/" + prefix, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Unsafe SDK link: " + name);
                }
                entry.LinkName = item.LinkName;
                links.Add(name);
            }
            Destination(name).WriteEntry(entry);
        }
        if (links.Count > 0)
        {
            var linkLookup = links.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var name in names)
            {
                for (var slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', slash + 1))
                {
                    if (linkLookup.Contains(name.AsSpan(0, slash)))
                    {
                        throw new InvalidDataException("SDK member under symbolic link");
                    }
                }
            }
        }
    }

    private static void WritePackages(Stream output, string archive, string[] replacements, string? expected)
    {
        using var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
        using var writer = new TarWriter(gzip, TarEntryFormat.Gnu);
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Add(string name, Stream stream)
        {
            using var hashing = new HashingReadStream(stream);
            writer.WriteEntry(Entry(name, hashing));
            hashes.Add(name, hashing.GetHashHexLower());
        }

        var overlay = replacements.ToDictionary(path => Staging.Safe(Path.GetFileName(path)), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Read(archive))
        {
            var name = Member(item);
            if (name.Contains('/') || Path.GetExtension(name) is not (".nupkg" or ".xml" or ".props"))
            {
                continue;
            }
            if (!seen.Add(name) || item.EntryType != TarEntryType.RegularFile || item.DataStream is null)
            {
                throw new InvalidDataException("Duplicate or invalid bootstrap member: " + name);
            }
            if (!overlay.ContainsKey(name))
            {
                // Both streams are compressed. Buffer only the current member for TarWriter.
                using var data = new MemoryStream(checked((int)item.Length));
                item.DataStream.CopyTo(data);
                data.Position = 0;
                Add(name, data);
            }
        }
        foreach (var (name, path) in overlay.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            using var data = File.OpenRead(path);
            Add(name, data);
        }
        using var inventory = new MemoryStream();
        using (var json = new Utf8JsonWriter(inventory))
        {
            json.WriteStartObject();
            foreach (var (name, hash) in hashes)
            {
                json.WriteString(name, hash);
            }
            json.WriteEndObject();
        }
        if (Checksums.Sha256(inventory.GetBuffer().AsSpan(0, (int)inventory.Length)) != expected)
        {
            throw new InvalidDataException("Portable bootstrap archive identity mismatch");
        }
    }
}
