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
}
