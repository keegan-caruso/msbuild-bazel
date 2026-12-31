using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public sealed class SourceSdkArchiveTests : ToolFixture
{
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private void WriteArchive(string path, params (string Name, string Content)[] files)
    {
        using var gzip = new GZipStream(File.Create(PathOf(path)), CompressionLevel.Fastest);
        using var writer = new TarWriter(gzip);
        foreach (var (name, content) in files)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                Mode = UnixFileMode.UserExecute | UnixFileMode.UserRead,
                DataStream = stream,
            });
        }
    }

    private (int Code, string Stdout, string Stderr) Prepare() =>
        Run(Dotnet, [ArtifactRunner, "prepare-sdk", "vmr.gz", "rc.gz", "raw.gz", "script", "pin.json",
            "source.tar", "bootstrap.tar", "a.nupkg"], Root);

    public SourceSdkArchiveTests()
    {
        WriteArchive("vmr.gz", ("vmr/build.sh", "source"), ("vmr/" + new string('a', 150), "long"));
        WriteArchive("rc.gz", ("./dotnet", "host"));
        WriteArchive("raw.gz", ("a.nupkg", "old"), ("versions.props", "props"), ("nested/ignored.xml", "ignored"));
        Write("script", "build");
        Write("a.nupkg", "new");
        var inventory = JsonSerializer.Serialize(new Dictionary<string, string> { ["a.nupkg"] = Hash("new"), ["versions.props"] = Hash("props") });
        Write("pin.json", JsonSerializer.Serialize(new { portableBootstrap = new { inventorySha256 = Hash(inventory) } }));
    }

    [Fact]
    public void PreparesNormalizedSourceAndReplacedBootstrap()
    {
        var result = Prepare();
        Assert.True(result.Code == 0, result.Stderr);
        using var source = new TarReader(File.OpenRead(PathOf("source.tar")));
        var build = source.GetNextEntry()!;
        Assert.Equal("build.sh", build.Name);
        Assert.True(build.Mode.HasFlag(UnixFileMode.UserExecute));
        Assert.Equal(1980, build.ModificationTime.Year);
        Assert.Equal(default(DateTimeOffset), Assert.IsType<GnuTarEntry>(build).AccessTime);
        Assert.Equal(new string('a', 150), source.GetNextEntry()!.Name);
        Assert.Equal("build-native.sh", source.GetNextEntry()!.Name);
        using var bootstrap = new TarReader(File.OpenRead(PathOf("bootstrap.tar")));
        Assert.Equal(".dotnet/dotnet", bootstrap.GetNextEntry()!.Name);
        var packages = bootstrap.GetNextEntry()!;
        Assert.Equal("prereqs/packages/archive/Private.SourceBuilt.Artifacts.Bootstrap.tar.gz", packages.Name);
        using var nested = new TarReader(new GZipStream(packages.DataStream!, CompressionMode.Decompress));
        Assert.Equal("versions.props", nested.GetNextEntry()!.Name);
        var replacement = nested.GetNextEntry()!;
        Assert.Equal("a.nupkg", replacement.Name);
        Assert.Equal("new", new StreamReader(replacement.DataStream!).ReadToEnd());
        Assert.Null(nested.GetNextEntry());
    }

    private void Package(params string[] arguments)
    {
        var result = Run(Dotnet, [ArtifactRunner, .. arguments], Root, new Dictionary<string, string?>() { ["PATH"] = "" });
        Assert.True(result.Code == 0, result.Stderr);
    }

    [Fact]
    public void InstallerUsesOriginalModesAndRelativeLinks()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("sdk/bin/tool", "binary");
        File.SetUnixFileMode(PathOf("sdk/bin/tool"), (UnixFileMode)0x124);
        var longName = new string('x', 140);
        string[] entries = ["bin-peer\t755\t\td", "bin\t751\t\td", "bin/tool\t744\t\tf", "empty\t755\t\td", "bin/link\t777\t../empty\tl",
            $"bin/long\t777\t{longName}\tl", $"bin/{longName}\t755\t\td"];
        File.WriteAllLines(PathOf("modes"), entries);
        Package("sdk-archive", "sdk", "one.tar.gz", "modes");
        File.WriteAllLines(PathOf("modes"), entries.Reverse());
        Package("sdk-archive", "sdk", "two.tar.gz", "modes");
        Assert.Equal(File.ReadAllBytes(PathOf("one.tar.gz")), File.ReadAllBytes(PathOf("two.tar.gz")));

        Package("sdk-layout", "one.tar.gz", "unpacked", "full", "", "", "", "", "", "");
        Assert.Equal("binary", Read("unpacked/bin/tool"));

        // Readers that apply the ustar prefix to GNU entries must still see "." at the root.
        using (var raw = new GZipStream(File.OpenRead(PathOf("one.tar.gz")), CompressionMode.Decompress))
        {
            Span<byte> header = stackalloc byte[512];
            raw.ReadExactly(header);
            Assert.Equal(new byte[24], header.Slice(345, 24).ToArray());
        }
        using var tar = new TarReader(new GZipStream(File.OpenRead(PathOf("one.tar.gz")), CompressionMode.Decompress));
        var members = new Dictionary<string, (TarEntryType Type, int Mode, string? Target)>();
        while (tar.GetNextEntry() is { } entry)
        {
            Assert.Equal(DateTimeOffset.UnixEpoch, entry.ModificationTime);
            Assert.Equal(0, entry.Uid);
            Assert.Equal(0, entry.Gid);
            members.Add(entry.Name, (entry.EntryType, (int)entry.Mode, entry.LinkName));
            if (entry.Name == "bin/tool") Assert.Equal("binary", new StreamReader(entry.DataStream!).ReadToEnd());
        }
        Assert.Equal([".", "bin", "bin/link", "bin/long", "bin/tool", "bin/" + longName, "bin-peer", "empty"], members.Keys.ToArray());
        Assert.Equal((TarEntryType.SymbolicLink, 0x1ff, longName), members["bin/long"]);
        Assert.Equal(0x1e9, members["bin"].Mode);
        Assert.Equal(0x1e4, members["bin/tool"].Mode);
        Assert.Equal(TarEntryType.Directory, members["empty"].Type);
        Assert.Equal((TarEntryType.SymbolicLink, 0x1ff, "../empty"), members["bin/link"]);
    }

    [Theory]
    [InlineData("../escape\t755\t\td", "Unsafe logical path")]
    [InlineData("link\t777\t/absolute\tl", "Unsafe SDK link")]
    [InlineData("link\t777\t../sdk/tool\tl", "Unsafe SDK link")]
    [InlineData("link\t777\tmissing\tl", "Missing SDK link")]
    [InlineData("link\t777\ttool\tl\nlink/file\t644\t\tf", "Invalid SDK parent")]
    [InlineData("tool\t644\t\tf", "duplicate member")]
    public void RejectsInvalidInstallerMetadata(string entry, string message)
    {
        if (OperatingSystem.IsWindows()) return;
        Write("sdk/tool", "binary");
        Write("modes", "tool\t744\t\tf\n" + entry + "\n");
        var result = Run(Dotnet, [ArtifactRunner, "sdk-archive", "sdk", "out.tar.gz", "modes"], Root);
        Assert.NotEqual(0, result.Code);
        Assert.Contains(message, result.Stderr);
    }

    [Fact]
    public void RuntimeDereferencesSandboxLinksAndRemovesWriteBits()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("source", "host");
        File.SetUnixFileMode(PathOf("source"), (UnixFileMode)0x1ed);
        Write("layout/shared/a file", "assembly");
        File.SetUnixFileMode(PathOf("layout/shared/a file"), (UnixFileMode)0x1a4);
        File.CreateSymbolicLink(PathOf("layout/dotnet"), PathOf("source"));
        Package("runtime-archive", "layout", "runtime.tar.gz");
        Package("runtime-inventory", "layout", "layout.inventory");
        Assert.Equal($"644 shared/a file\n755 dotnet\n{Hash("host")}  ./dotnet\n{Hash("assembly")}  ./shared/a file\n", Read("layout.inventory"));
        using var tar = new TarReader(new GZipStream(File.OpenRead(PathOf("runtime.tar.gz")), CompressionMode.Decompress));
        Assert.Equal(".", tar.GetNextEntry()!.Name);
        var host = tar.GetNextEntry()!;
        Assert.Equal("dotnet", host.Name);
        Assert.Equal(TarEntryType.RegularFile, host.EntryType);
        Assert.Equal(0x16d, (int)host.Mode);
        Assert.Equal("host", new StreamReader(host.DataStream!).ReadToEnd());
        Assert.Equal(0x16d, (int)tar.GetNextEntry()!.Mode);
        Assert.Equal(0x124, (int)tar.GetNextEntry()!.Mode);
        Assert.Null(tar.GetNextEntry());
    }

    [Fact]
    public void RejectsChangedPackage()
    {
        Write("a.nupkg", "tampered");
        var result = Prepare();
        Assert.NotEqual(0, result.Code);
        Assert.Contains("identity mismatch", result.Stderr);
    }

    [Theory]
    [InlineData("vmr/../escape", "Unsafe logical path")]
    [InlineData("vmr/file", "Duplicate SDK member")]
    [InlineData("other/file", "Unexpected source root")]
    public void RejectsInvalidSource(string member, string message)
    {
        WriteArchive("vmr.gz", ("vmr/file", "source"), (member, "invalid"));
        var result = Prepare();
        Assert.NotEqual(0, result.Code);
        Assert.Contains(message, result.Stderr);
    }

    [Theory]
    [InlineData("linux-arm64", true)]
    [InlineData("debian.13-arm64", true)]
    [InlineData("ubuntu.26.04-arm64", true)]
    [InlineData("debian.13-x64", false)]
    [InlineData("../bad-arm64", false)]
    [InlineData("missing", false)]
    [InlineData("duplicate", false)]
    public void ConstructsPortableAndBootstrapApphostPacks(string rid, bool valid)
    {
        const string member = "11.0.1/runtimes/linux-arm64/native/apphost";
        const string host = "packs/Microsoft.NETCore.App.Host.";
        string Identifier(string value) => $"<NETCoreSdkRuntimeIdentifier>{value}</NETCoreSdkRuntimeIdentifier>";
        var properties = rid switch
        {
            "missing" => "",
            "duplicate" => Identifier("linux-arm64") + Identifier("debian.13-arm64"),
            _ => Identifier(rid),
        };
        Write("compiler/sdk/11.0.101/Microsoft.NETCoreSdk.BundledVersions.props",
            $"<Project>\r\n<PropertyGroup>{properties}</PropertyGroup>\r\n</Project>");
        foreach (var path in new[] { "compiler/dotnet", "compiler/host/fxr", "compiler/shared/core",
            "compiler/packs/Microsoft.AspNetCore.App.Ref/web", "ref/core", "runtime/core", "source host" })
            Write(path, path);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(PathOf("source host"), (UnixFileMode)0x1ed);
        Write("request.json", JsonSerializer.Serialize(new { output = "apphost" }));
        Write("params", JsonSerializer.Serialize(new { source = "source host", path = member }) + "\n");
        var pack = Run(Dotnet, [ArtifactRunner, "layout", "request.json", "@params"], Root);
        Assert.True(pack.Code == 0, pack.Stderr);
        foreach (var kind in new[] { "file", "tree" })
        {
            var result = Run(Dotnet, [ArtifactRunner, "pack-sdk-layout", "compiler", kind, member, kind,
                "ref", "runtime", kind == "file" ? "source host" : "apphost"], Root);
            if (!valid)
            {
                Assert.NotEqual(0, result.Code);
                Assert.Contains("NETCoreSdkRuntimeIdentifier", result.Stderr);
                continue;
            }
            Assert.True(result.Code == 0, result.Stderr);
            foreach (var name in new[] { "linux-arm64", rid })
            {
                var file = PathOf(kind, host + name, "11.0.1/runtimes", name, "native/apphost");
                Assert.Equal("source host", File.ReadAllText(file));
                if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)0x1ed, File.GetUnixFileMode(file));
            }
        }
    }

    [Fact]
    public void ChecksBothRuntimeStamps()
    {
        foreach (var name in new[] { "dotnet", "host/fxr/11.0.1/libhostfxr.so", "LICENSE.txt", "ThirdPartyNotices.txt" })
            Write(name, name);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(PathOf("dotnet"), (UnixFileMode)0x1ed);
        const string core = "shared/Microsoft.NETCore.App/11.0.1/.version";
        const string web = "shared/Microsoft.AspNetCore.App/11.0.1/.version";
        foreach (var error in new[] { "", core, web })
        {
            Write(core, (error == core ? "wrong" : "revision") + "\n11.0.1\n");
            Write(web, "revision\n" + (error == web ? "11.0.0" : "11.0.1") + "\n");
            var result = Run(Dotnet, [ArtifactRunner, "source-runtime-layout", error == "" ? "ok" : error == core ? "core" : "web",
                "revision", "dotnet", "host", "shared", "LICENSE.txt", "ThirdPartyNotices.txt"], Root);
            if (error == "")
            {
                Assert.True(result.Code == 0, result.Stderr);
                Assert.Equal(Read(web), Read("ok/" + web));
            }
            else
            {
                Assert.NotEqual(0, result.Code);
                Assert.Contains("VMR commit revision", result.Stderr);
            }
        }
    }

    [Fact]
    public void RecompressionPreservesTarBytesAndChecksums()
    {
        if (OperatingSystem.IsWindows()) return;
        var tool = Tool("Zstd");
        using (var gzip = new GZipStream(File.Create(PathOf("sdk.tar.gz")), CompressionLevel.Fastest))
        using (var writer = new TarWriter(gzip))
        {
            using var host = new MemoryStream("host"u8.ToArray());
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "dotnet") { Mode = (UnixFileMode)0x1ed, DataStream = host });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "sdk/link") { LinkName = "../dotnet" });
        }
        foreach (var name in new[] { "first", "second" })
        {
            Package("sdk-zstd", tool, "sdk.tar.gz", name + ".tar.zst", name + ".json");
        }
        var compressed = File.ReadAllBytes(PathOf("first.tar.zst"));
        Assert.Equal(compressed, File.ReadAllBytes(PathOf("second.tar.zst")));
        Assert.Equal(Read("first.json"), Read("second.json"));
        var decode = Run(tool, ["-d", "first.tar.zst", "-o", "decoded.tar"], Root);
        Assert.True(decode.Code == 0, decode.Stderr);
        using var original = new GZipStream(File.OpenRead(PathOf("sdk.tar.gz")), CompressionMode.Decompress);
        using var tar = new MemoryStream();
        original.CopyTo(tar);
        Assert.Equal(tar.ToArray(), File.ReadAllBytes(PathOf("decoded.tar")));
        using var report = JsonDocument.Parse(Read("first.json"));
        foreach (var (key, file) in new[] { ("upstreamGzipSha256", "sdk.tar.gz"), ("tarSha256", "decoded.tar"), ("zstdSha256", "first.tar.zst") })
        {
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PathOf(file)))), report.RootElement.GetProperty(key).GetString());
        }
        Assert.Equal("1.5.7", report.RootElement.GetProperty("zstdVersion").GetString());
        Assert.Equal(1, report.RootElement.GetProperty("compression").GetProperty("checksum_flag").GetInt32());

        File.CreateSymbolicLink(PathOf("input.tar.zst"), "first.tar.zst");
        (int Code, string Stdout, string Stderr) Extract(string output) =>
            Run(Dotnet, [ArtifactRunner, "sdk-layout", "input.tar.zst", output, "full", "", "", "", "", "", ""],
                Root, new Dictionary<string, string?> { ["SDK_ZSTD"] = tool, ["PATH"] = "" });
        var result = Extract("layout");
        Assert.True(result.Code == 0, result.Stderr);
        Assert.Equal("host", Read("layout/sdk/link"));
        Assert.Equal("../dotnet", new FileInfo(PathOf("layout/sdk/link")).LinkTarget);
        Assert.Equal((UnixFileMode)0x1ed, File.GetUnixFileMode(PathOf("layout/dotnet")));
        compressed[^1] ^= 1;
        File.WriteAllBytes(PathOf("first.tar.zst"), compressed);
        Assert.NotEqual(0, Extract("corrupt").Code);
        File.WriteAllBytes(PathOf("first.tar.zst"), tar.ToArray());
        Assert.NotEqual(0, Extract("uncompressed").Code);
    }

    [Fact]
    public void ExtractsOverlayAndRejectsTraversal()
    {
        using (var zip = ZipFile.Open(PathOf("pack.nupkg"), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("ref/demo").Open())) writer.Write("overlay");
        foreach (var unsafePath in new[] { false, true })
        {
            var result = Run(Dotnet, [ArtifactRunner, "sdk-layout", "rc.gz", unsafePath ? "bad" : "layout",
                "full", "Ref", "", "", "", "", "", "pack.nupkg", unsafePath ? "../outside" : "packs/Ref"], Root);
            if (unsafePath)
            {
                Assert.NotEqual(0, result.Code);
                Assert.Contains("Unsafe logical path", result.Stderr);
            }
            else
            {
                Assert.True(result.Code == 0, result.Stderr);
                Assert.Equal("overlay", Read("layout/packs/Ref/ref/demo"));
            }
        }
    }

    [Fact]
    public void SelectsNativeSourcesAndSealsGeneratedVersions()
    {
        if (OperatingSystem.IsWindows()) return;
        const string revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string prefix = "runtime-" + revision + "/";
        const string marker = "@(#)No version information produced";
        var fields = "AssemblyMajor AssemblyMinor FileMajor FileMinor FileBuild FileRevision ProductMajor ProductMinor ProductPatch Product".Split(' ');
        WriteArchive("runtime.gz", (prefix + "eng/Versions.props", """
            <Project><PropertyGroup><ProductVersion>$(MajorVersion).$(MinorVersion).$(PatchVersion)</ProductVersion>
            <MajorVersion>11</MajorVersion><MinorVersion>0</MinorVersion><PatchVersion>1</PatchVersion></PropertyGroup></Project>
            """),
            (prefix + "eng/native/version/_version.h", "00,00,00,00000 \"0.0.0\""),
            (prefix + "eng/native/version/runtime_version.h", string.Concat(fields.Select(f => $"#define Runtime{f}Version 0\n"))),
            (prefix + "eng/native/version/_version.c", marker + "\n" + marker),
            (prefix + "eng/common/native/build.sh", "build"),
            (prefix + "src/native/BUILD", "nested"),
            (prefix + "src/coreclr/file", "coreclr"),
            (prefix + "src/unrelated", "skip"));
        var mismatch = Run(Dotnet, [ArtifactRunner, "runtime-native-sources", "runtime.gz", revision, "11.0.2", "bad.tar"], Root);
        Assert.NotEqual(0, mismatch.Code);
        Assert.Contains("Native product version differs", mismatch.Stderr);
        foreach (var dest in new[] { "first.tar", "second.tar" })
        {
            var result = Run(Dotnet, [ArtifactRunner, "runtime-native-sources", "runtime.gz", revision, "11.0.1", dest], Root);
            Assert.True(result.Code == 0, result.Stderr);
        }
        Assert.Equal(File.ReadAllBytes(PathOf("first.tar")), File.ReadAllBytes(PathOf("second.tar")));
        using var reader = new TarReader(File.OpenRead(PathOf("first.tar")));
        Dictionary<string, string> contents = [];
        while (reader.GetNextEntry() is { } file)
            if (file.DataStream != null) contents.Add(file.Name, new StreamReader(file.DataStream).ReadToEnd());
        Assert.Contains("#define RuntimeProductVersion 11.0.1\n", contents["artifacts/obj/runtime_version.h"]);
        Assert.Equal("11,0,1,0 \"11.0.1\"", contents["artifacts/obj/_version.h"]);
        var version = "@(#)Version 11.0.1 @Commit: " + revision;
        Assert.Equal(version + "\n" + version, contents["artifacts/obj/_version.c"]);
        Assert.Equal("nested", contents["src/native/BUILD"]);
        Assert.Equal("build", contents["eng/common/native/build.sh"]);
        Assert.Equal("coreclr", contents["src/coreclr/file"]);
        Assert.DoesNotContain("eng/Versions.props", contents.Keys);
        Assert.DoesNotContain("src/unrelated", contents.Keys);
    }
}
