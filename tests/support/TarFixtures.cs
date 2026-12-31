using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

internal static class TarFixtures
{
    internal static TarWriter Uncompressed(string path, TarEntryFormat format = TarEntryFormat.Ustar) =>
        new(File.Create(path), format);

    internal static TarWriter Compressed(string path, TarEntryFormat format = TarEntryFormat.Pax) =>
        new(new GZipStream(File.Create(path), CompressionLevel.Fastest), format);

    internal static void AddText(TarWriter writer, string name, string text, UnixFileMode? mode = null)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        TarEntry entry = writer.Format == TarEntryFormat.Ustar
            ? new UstarTarEntry(TarEntryType.RegularFile, name) { Mode = (UnixFileMode)0x1a4, ModificationTime = DateTimeOffset.UnixEpoch }
            : new PaxTarEntry(TarEntryType.RegularFile, name);
        if (mode.HasValue) entry.Mode = mode.Value;
        entry.DataStream = stream;
        writer.WriteEntry(entry);
    }

    internal static void FixtureArchive(string archive, params (string Name, string Text)[] entries)
    {
        Directory.CreateDirectory(GetDirectoryName(archive)!);
        using var tar = Compressed(archive);
        foreach (var (name, text) in entries) AddText(tar, name, text);
    }
}
