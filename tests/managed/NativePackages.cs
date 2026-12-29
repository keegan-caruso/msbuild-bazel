using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

public sealed class NativePackages : ArtifactFixture
{
    [Fact]
    public void NativeArchiveIntegrity()
    {
        var archive = PathOf("native.tar.gz");
        using (var stream = new GZipStream(File.Create(archive), CompressionMode.Compress))
        using (var tar = new TarWriter(stream))
        {
            foreach (var path in new[] { "usr/bin/tool", "etc/config" })
            {
                using var payload = new MemoryStream("tool"u8.ToArray());
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = payload });
            }
        }
        var request = new { archive, archiveSha256 = Digest(archive), output = PathOf("native") };
        Reject("native-toolchain", request with { archiveSha256 = new string('0', 64) });
        Invoke("native-toolchain", request);
        ExpectBytes("tool", "native/usr/bin/tool");
    }

    private const string Packages = "native-toolchain-packages";

    private static void RequireAssembler()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() &&
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Any(dir => File.Exists(Path.Combine(dir, "dpkg-deb"))), "Linux package assembler");
    }

    private JsonObject Deb(string name, string packageName)
    {
        var archive = PathOf(name + ".deb");
        var built = Run("dpkg-deb", ["--build", PathOf("deb"), archive]);
        Assert.True(built.Code == 0, built.Stdout + built.Stderr);
        return new JsonObject
        {
            ["name"] = "fixture",
            ["archive"] = archive,
            ["sha256"] = Digest(archive),
            ["licensePath"] = $"usr/share/doc/{packageName}/copyright"
        };
    }

    [Fact]
    public void NativePackageLinkerScriptUsesDeclaredSysroot()
    {
        RequireAssembler();
        Write("deb/DEBIAN/control", "Package: fixture\nVersion: 1.0\nArchitecture: all\nMaintainer: fixture\nDescription: native layout control\n");
        var files = new Dictionary<string, string>
        {
            ["usr/lib/fixture/libc.so"] = "/* GNU ld script\nGROUP (/lib/fixture/libc.so.6\t/lib/fixture/libc.so.6 /usr/lib/fixture/libc_nonshared.a )\n",
            ["lib/fixture/libc.so.6"] = "locked native payload",
            ["usr/lib/fixture/libc_nonshared.a"] = "locked static payload",
            ["usr/share/doc/fixture/copyright"] = "fixture license",
            ["etc/config"] = "fixture config",
            ["usr/lib/fixture/empty"] = "",
            ["usr/share/locale/fixture"] = "optional translation"
        };
        foreach (var (name, text) in files)
            Write("deb/" + name, text);
        Directory.CreateDirectory(PathOf("deb/etc/empty"));
        Directory.CreateSymbolicLink(PathOf("deb/usr/lib/fixture/config"), "../../../etc/empty");
        var link = Run("ln", [PathOf("deb/usr/lib/fixture/libc_nonshared.a"), PathOf("deb/usr/lib/fixture/linked.a")]);
        Assert.True(link.Code == 0, link.Stderr);
        File.WriteAllLines(PathOf("files.manifest"), files.Keys.Select(k => k.StartsWith("lib/", StringComparison.Ordinal)
            ? "usr/" + k : k).Order(StringComparer.Ordinal));
        var packages = new[] { Deb("fixture", "fixture") };
        var request = new { packages, manifest = PathOf("files.manifest"), output = PathOf("native") };
        Invoke(Packages, request);
        Assert.Contains("GROUP (/usr/lib/fixture/libc.so.6\t/usr/lib/fixture/libc.so.6 /usr/lib/fixture/libc_nonshared.a )",
            Read("native/usr/lib/fixture/libc.so"));
        ExpectBytes(files["lib/fixture/libc.so.6"], "native/usr/lib/fixture/libc.so.6");

        var archive = PathOf("tools.tar");
        Invoke(Packages, new
        {
            packages,
            manifest = (string?)null,
            output = PathOf("complete"),
            archive,
            excludePrefixes = new[] { "usr/share/locale", "usr/share/doc" },
            symlinks = new Dictionary<string, string> { ["usr/bin/fixture"] = "usr/lib/fixture/libc_nonshared.a" }
        });
        ExpectBytes(files["etc/config"], "complete/etc/config");
        ExpectBytes(files["lib/fixture/libc.so.6"], "complete/usr/lib/fixture/libc.so.6");
        Assert.True(Directory.Exists(PathOf("complete/etc/empty")));
        Assert.Equal(PathOf("complete/etc/empty"), Directory.ResolveLinkTarget(PathOf("complete/usr/lib/fixture/config"), true)!.FullName);
        ExpectBytes(files["usr/lib/fixture/libc_nonshared.a"], "complete/usr/lib/fixture/linked.a");
        Assert.Equal(PathOf("complete/usr/lib/fixture/libc_nonshared.a"), File.ResolveLinkTarget(PathOf("complete/usr/bin/fixture"), true)!.FullName);
        Assert.False(Path.Exists(PathOf("complete/usr/share/locale")));
        ExpectBytes("fixture license", "complete/usr/share/doc/fixture/copyright");
        using (var tar = new TarReader(File.OpenRead(archive)))
        {
            TarEntry? alias = null;
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.Name is "usr/bin/fixture" or "./usr/bin/fixture")
                    alias = entry;
            }
            Assert.NotNull(alias);
            Assert.Equal(TarEntryType.SymbolicLink, alias.EntryType);
            Assert.Equal("../lib/fixture/libc_nonshared.a", alias.LinkName);
        }
        foreach (var name in new[] { "second", "third" })
            Invoke(Packages, new { packages, request.manifest, output = PathOf(name), archive = PathOf(name + ".tar") });
        Assert.Equal(File.ReadAllBytes(PathOf("second.tar")), File.ReadAllBytes(PathOf("third.tar")));

        foreach (var (name, target, error) in new[] { ("escaped", "../escape", "Unsafe logical path"), ("dangling", "usr/bin/missing", "dangling") })
            Assert.Contains(error, Reject(Packages, new
            {
                packages,
                manifest = (string?)null,
                output = PathOf(name),
                symlinks = new Dictionary<string, string> { ["usr/bin/fixture"] = target }
            }));
        Write("fixture.deb", "changed package");
        Assert.Contains("locked SHA-256", Reject(Packages, request with { output = PathOf("bad") }));
    }

    [Fact]
    public void NativePackageArchiveHandlesLinkedRootAndLongLinks()
    {
        RequireAssembler();
        if (!OperatingSystem.IsLinux()) return;
        Write("deb/DEBIAN/control", "Package: fixture\nVersion: 1.0\nArchitecture: all\nMaintainer: fixture\nDescription: archive control\n");
        Write("deb/usr/share/doc/fixture/copyright", "notice");
        Write("deb/usr/share/ca-certificates/a.crt", "first");
        Write("deb/usr/share/ca-certificates/b.crt", "second\n");
        Write("deb/etc/script", "/* GNU ld script */ GROUP (/lib/unchanged)");
        Write("deb/usr/bin/bwrap", "pinned sandbox fixture");
        var executableMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(PathOf("deb/usr/bin/bwrap"), executableMode);
        var target = "usr/share/" + new string('x', 96);
        Write("deb/" + target, "payload");
        Directory.CreateDirectory(PathOf("physical"));
        Directory.CreateSymbolicLink(PathOf("alias"), "physical");
        var packages = new[] { Deb("fixture", "fixture") };
        foreach (var name in new[] { "one", "two" })
        {
            Invoke(Packages, new
            {
                packages,
                manifest = (string?)null,
                output = PathOf("alias", name),
                archive = PathOf(name + ".tar"),
                symlinks = new Dictionary<string, string> { ["usr/lib/alias.so"] = "etc/script" },
                archiveSymlinks = new Dictionary<string, string> { ["bin"] = "usr/bin", ["long"] = target },
                archiveEmptyDirs = new[] { "source" },
                exportFiles = new Dictionary<string, string> { ["usr/bin/bwrap"] = PathOf(name + ".bwrap") },
                caCertificatesBundle = "etc/bundle"
            });
            ExpectBytes("/* GNU ld script */ GROUP (/lib/unchanged)", $"physical/{name}/etc/script");
            ExpectBytes("pinned sandbox fixture", name + ".bwrap");
            Assert.Equal(executableMode, File.GetUnixFileMode(PathOf(name + ".bwrap")));
        }
        Assert.Equal(File.ReadAllBytes(PathOf("one.tar")), File.ReadAllBytes(PathOf("two.tar")));
        using var tar = new TarReader(File.OpenRead(PathOf("one.tar")));
        var entries = new Dictionary<string, TarEntryType>();
        string? link = null;
        string? bundle = null;
        while (tar.GetNextEntry() is { } entry)
        {
            entries.Add(entry.Name, entry.EntryType);
            if (entry.Name == "long")
                link = entry.LinkName;
            if (entry.Name == "etc/bundle")
            {
                using var reader = new StreamReader(entry.DataStream!, leaveOpen: true);
                bundle = reader.ReadToEnd();
            }
        }
        Assert.Equal(TarEntryType.SymbolicLink, entries["bin"]);
        Assert.Equal(TarEntryType.Directory, entries["source"]);
        Assert.Equal(target, link);
        Assert.Equal("first\nsecond\n", bundle);
    }

    [Fact]
    public void NativePackageMergedUsrAliases()
    {
        RequireAssembler();
        Write("deb/DEBIAN/control", "Package: merged-fixture\nVersion: 1.0\nArchitecture: all\nMaintainer: fixture\nDescription: merged usr control\n");
        string[] names = ["bin", "lib", "sbin"];
        foreach (var name in names)
        {
            Write($"deb/usr/{name}/member", name);
            Directory.CreateSymbolicLink(PathOf("deb", name), "usr/" + name);
        }
        File.CreateSymbolicLink(PathOf("deb/usr/bin/nested-link"), "member");
        Write("deb/etc/config", "config");
        Write("deb/usr/share/doc/merged-fixture/copyright", "notice");

        var packages = new[] { Deb("valid", "merged-fixture") };
        var valid = new { packages, manifest = (string?)null, output = PathOf("valid") };
        Invoke(Packages, valid);
        foreach (var name in names)
        {
            ExpectBytes(name, $"valid/usr/{name}/member");
            Assert.Null(new DirectoryInfo(PathOf("valid/usr", name)).LinkTarget);
        }
        Assert.Equal("member", new FileInfo(PathOf("valid/usr/bin/nested-link")).LinkTarget);
        Write("merged-manifest", "etc/config\nusr/bin/member\nusr/lib/member\nusr/sbin/member\nusr/share/doc/merged-fixture/copyright\n");
        Invoke(Packages, valid with { manifest = PathOf("merged-manifest"), output = PathOf("selected") });
        ExpectBytes("bin", "selected/usr/bin/member");

        foreach (var (name, target) in new[] { ("hostile", "../escape"), ("wrong-target", "usr/lib") })
        {
            File.Delete(PathOf("deb/bin"));
            Directory.CreateSymbolicLink(PathOf("deb/bin"), target);
            Assert.Contains("Invalid native package root alias", Reject(Packages,
                valid with { packages = [Deb(name, "merged-fixture")], output = PathOf(name) }));
        }
        var duplicate = packages[0].DeepClone().AsObject();
        duplicate["name"] = "duplicate";
        Assert.Contains("Duplicate native toolchain package file", Reject(Packages,
            valid with { packages = [packages[0], duplicate], output = PathOf("duplicate") }));
    }
}
