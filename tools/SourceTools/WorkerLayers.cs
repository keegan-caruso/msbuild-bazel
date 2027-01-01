using System.CommandLine;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace RulesMSBuild.SourceTools;

internal static partial class WorkerLayers
{
    internal static void AddCommands(RootCommand root)
    {
        foreach (var name in new[] { "trim-worker-layer", "glibc-overlay" })
        {
            var command = CliHost.CreateCommand(name, "Transform Debian worker package archives without extracting links.");
            var source = new Argument<string>("source");
            var output = new Argument<string>("output");
            command.Add(source);
            command.Add(output);
            command.SetAction(result =>
            {
                Transform(result.GetRequiredValue(source), result.GetRequiredValue(output), name == "glibc-overlay");
                return 0;
            });
            root.Add(command);
        }
    }

    private static bool Keep(string name)
    {
        var path = name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name;
        if (path is "usr/bin/cpack" or "usr/bin/ctest")
        {
            return false;
        }
        if (path.StartsWith("usr/share/", StringComparison.Ordinal))
        {
            var parts = path[10..].Split('/', 2);
            if (parts[0] == "doc")
            {
                var rest = parts.Length == 2 ? parts[1] : "";
                return !rest.Contains('/') || rest.EndsWith("/copyright", StringComparison.Ordinal);
            }
            return parts[0] is not ("man" or "info" or "locale" or "i18n");
        }
        if (path.StartsWith("usr/lib/aarch64-linux-gnu/", StringComparison.Ordinal) ||
            path.StartsWith("usr/lib/x86_64-linux-gnu/", StringComparison.Ordinal))
        {
            var library = path.Split('/', 4)[3];
            if (library is "libssl.a" or "libcrypto.a" ||
                (library.StartsWith("libicu", StringComparison.Ordinal) && library.EndsWith(".a", StringComparison.Ordinal)))
            {
                return false;
            }
        }
        return true;
    }

    [GeneratedRegex(@"(?<![^\t\n\r\f\v (,])/lib/", RegexOptions.CultureInvariant)]
    private static partial Regex LibraryPath();

    private static void Transform(string source, string output, bool overlay)
    {
        using var input = File.OpenRead(source);
        // Debian package data archives may be gzip-compressed; flattened layers are plain tar.
        var first = input.ReadByte();
        var second = input.ReadByte();
        input.Position = 0;
        using Stream package = overlay && first == 0x1f && second == 0x8b
            ? new GZipStream(input, CompressionMode.Decompress) : input;
        using var reader = new TarReader(package);
        using var writer = new TarWriter(File.Create(output), TarEntryFormat.Gnu);
        while (reader.GetNextEntry() is { } entry)
        {
            if (!overlay)
            {
                // Python tarfile normalizes directory names before filtering.
                if (Keep(entry.EntryType == TarEntryType.Directory ? entry.Name.TrimEnd('/') : entry.Name))
                {
                    writer.WriteEntry(new GnuTarEntry(entry)
                    {
                        // Omit optional GNU timestamps, as CreateEntry does,
                        // to remain readable by Python tarfile's ustar parser.
                        AccessTime = default,
                        ChangeTime = default,
                    });
                }
                continue;
            }
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                !entry.Name.EndsWith(".so", StringComparison.Ordinal))
            {
                continue;
            }
            using var bytes = new MemoryStream();
            entry.DataStream!.CopyTo(bytes);
            // Latin1 maps every byte directly, preserving arbitrary script bytes.
            var script = Encoding.Latin1.GetString(bytes.ToArray());
            if (!script.StartsWith("/* GNU ld script", StringComparison.Ordinal))
            {
                continue;
            }
            var updated = LibraryPath().Replace(script, "/usr/lib/");
            if (updated == script)
            {
                continue;
            }
            using var data = new MemoryStream(Encoding.Latin1.GetBytes(updated));
            var name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
            var rewritten = NativeToolchainArchive.CreateEntry(TarEntryType.RegularFile, name, (UnixFileMode)0x1a4);
            rewritten.DataStream = data;
            writer.WriteEntry(rewritten);
        }
    }
}
