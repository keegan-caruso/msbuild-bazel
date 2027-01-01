using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

public sealed class WorkerLayers : ToolFixture
{
    private static void Add(TarWriter writer, string name, string content)
    {
        using var data = new MemoryStream(Encoding.Latin1.GetBytes(content));
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name,
            new Dictionary<string, string> { ["atime"] = "0", ["ctime"] = "0" })
        {
            Mode = (UnixFileMode)0x1ed,
            ModificationTime = DateTimeOffset.FromUnixTimeSeconds(123),
            DataStream = data,
        });
    }

    private void Run(string command, string output) =>
        DotnetRun([SourceRunner, command, PathOf("input.tar"), PathOf(output)], Root).Check();

    [Fact]
    public void LinkerOverlay()
    {
        const string script = "/* GNU ld script */\nGROUP (/lib/libc.so.6, /usr/lib/libc.a AS_NEEDED(/lib/ld.so))\n/lib/root.so x/lib/relative.so =/lib/sysroot.so\n";
        using (var writer = new TarWriter(File.Create(PathOf("input.tar"))))
        {
            Add(writer, "./usr/lib/libc.so", script);
            Add(writer, "./usr/lib/libfoo.so", "ELF /lib/");
            Add(writer, "./usr/lib/other.txt", script);
            Add(writer, "./usr/lib/unchanged.so", "/* GNU ld script */ /usr/lib/libc.so");
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "./usr/lib/link.so") { LinkName = "libc.so" });
        }
        Run("glibc-overlay", "overlay.tar");
        Run("glibc-overlay", "second.tar");
        Assert.Equal(File.ReadAllBytes(PathOf("overlay.tar")), File.ReadAllBytes(PathOf("second.tar")));
        using var reader = new TarReader(File.OpenRead(PathOf("overlay.tar")));
        var entry = reader.GetNextEntry()!;
        Assert.Equal("usr/lib/libc.so", entry.Name);
        Assert.Equal((UnixFileMode)0x1a4, entry.Mode);
        Assert.Equal(DateTimeOffset.UnixEpoch, entry.ModificationTime);
        Assert.Equal(script.Replace("(/lib/", "(/usr/lib/", StringComparison.Ordinal)
            .Replace(", /lib/", ", /usr/lib/", StringComparison.Ordinal)
            .Replace("\n/lib/", "\n/usr/lib/", StringComparison.Ordinal),
            new StreamReader(entry.DataStream!, Encoding.Latin1).ReadToEnd());
        Assert.Null(reader.GetNextEntry());

        using (var raw = File.OpenRead(PathOf("input.tar")))
        using (var gzip = new GZipStream(File.Create(PathOf("input.gz")), CompressionLevel.Fastest))
        {
            raw.CopyTo(gzip);
        }
        DotnetRun([SourceRunner, "glibc-overlay", PathOf("input.gz"), PathOf("compressed.tar")], Root).Check();
        Assert.Equal(File.ReadAllBytes(PathOf("overlay.tar")), File.ReadAllBytes(PathOf("compressed.tar")));
    }

    [Fact]
    public void TrimPreservesNoticesLinksAndMetadata()
    {
        string[] omitted = [
            "usr/share/doc/foo/README", "usr/share/man/man1/foo.1", "usr/share/locale/de/messages",
            "usr/share/info/foo.info", "usr/share/i18n/locales/de", "usr/bin/cpack", "usr/bin/ctest",
            "usr/lib/x86_64-linux-gnu/libicudata.a", "usr/lib/x86_64-linux-gnu/libssl.a",
            "usr/lib/aarch64-linux-gnu/libicudata.a", "usr/lib/aarch64-linux-gnu/libcrypto.a",
            "usr/lib/aarch64-linux-gnu/libssl.a",
        ];
        string[] retained = [
            "usr/share/doc/foo/copyright", "usr/share/doc/foo/examples/copyright",
            "usr/share/common-licenses/GPL-2", "usr/share/zoneinfo/Etc/UTC", "usr/lib/locale/C.utf8/LC_CTYPE",
            "usr/lib/aarch64-linux-gnu/libicuuc.so", "usr/lib/aarch64-linux-gnu/libz.a",
            "usr/lib/x86_64-linux-gnu/libz.a", "usr/bin/cmake",
            "usr/share/doc/foo", "usr/lib/x86_64-linux-gnu/nested/libicu.a",
            "usr/share/doc/foo/" + new string('a', 130) + "/copyright",
        ];
        using (var writer = new TarWriter(File.Create(PathOf("input.tar"))))
        {
            foreach (var name in omitted.Concat(retained))
            {
                Add(writer, "./" + name, "data");
            }
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./usr/share/doc/directory/") { Mode = (UnixFileMode)0x1ed });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "usr/share/doc/bar") { LinkName = "./foo" });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "usr/bin/cmake-link") { LinkName = "usr/bin/cmake" });
        }
        Run("trim-worker-layer", "first.tar");
        Run("trim-worker-layer", "second.tar");
        Assert.Equal(File.ReadAllBytes(PathOf("first.tar")), File.ReadAllBytes(PathOf("second.tar")));
        using var reader = new TarReader(File.OpenRead(PathOf("first.tar")));
        foreach (var name in retained)
        {
            var entry = reader.GetNextEntry()!;
            Assert.Equal("./" + name, entry.Name);
            Assert.Equal((UnixFileMode)0x1ed, entry.Mode);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(123), entry.ModificationTime);
            Assert.Equal("data", new StreamReader(entry.DataStream!).ReadToEnd());
        }
        var directory = reader.GetNextEntry()!;
        Assert.Equal("./usr/share/doc/directory/", directory.Name);
        Assert.Equal(TarEntryType.Directory, directory.EntryType);
        var link = reader.GetNextEntry()!;
        Assert.Equal(TarEntryType.SymbolicLink, link.EntryType);
        Assert.Equal("./foo", link.LinkName);
        link = reader.GetNextEntry()!;
        Assert.Equal(TarEntryType.HardLink, link.EntryType);
        Assert.Equal("usr/bin/cmake", link.LinkName);
        Assert.Null(reader.GetNextEntry());
    }
}
