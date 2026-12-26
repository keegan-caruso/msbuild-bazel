using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

public sealed class PackageExtraction : ArtifactFixture
{
    private JsonObject Package(string? extra = null)
    {
        var path = PathOf("example.nupkg");
        using (var archive = new ZipArchive(File.Create(path), ZipArchiveMode.Create))
        {
            void Add(string name, string text)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(text);
            }
            Add("Example.nuspec", "<package><metadata><id>Example</id><version>1.0.0</version></metadata></package>");
            Add("lib/net10.0/Example.dll", "fixture payload");
            if (extra != null)
                Add(extra, "escaped");
        }
        return new JsonObject
        {
            ["id"] = "Example",
            ["version"] = "1.0.0",
            ["archive"] = path,
            ["archiveSha256"] = Digest(path),
            ["contentHash"] = Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(path))),
            ["output"] = PathOf("package")
        };
    }

    private static string WrongHash => Convert.ToBase64String(Encoding.UTF8.GetBytes(new string('x', 64)));

    [Fact]
    public void LockedInventoryValidatesWithoutExpandingPackages()
    {
        var request = Package();
        var marker = PathOf("inventory.json");
        Invoke("validate-packages", new[] { request }, marker);
        Assert.False(Path.Exists(PathOf("package")));
        var expected = new JsonArray(new JsonObject
        {
            ["id"] = "example",
            ["version"] = "1.0.0",
            ["archiveSha256"] = request["archiveSha256"]!.DeepClone(),
            ["contentHash"] = request["contentHash"]!.DeepClone()
        });
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(Read("inventory.json"))));
        File.Delete(marker);
        (string, JsonNode, string)[] cases =
        [
            ("id", "Other", "identity differs"), ("version", "2.0.0", "identity differs"),
            ("archiveSha256", new string('0', 64), "locked archive hash"), ("contentHash", WrongHash, "locked content hash"),
            ("generated", true, "Expected a locked package")
        ];
        foreach (var (key, value, error) in cases)
        {
            var bad = request.DeepClone();
            bad[key] = value;
            Assert.Contains(error, Reject("validate-packages", new[] { request, bad }, marker));
            Assert.False(Path.Exists(marker));
            Assert.False(Path.Exists(PathOf("package")));
        }
    }

    [Fact]
    public void LockedInventoryRejectsUnsafeOrConflictingPaths()
    {
        var marker = PathOf("inventory.json");
        foreach (var (entry, error) in new[]
        {
            ("../outside", "Unsafe logical path"),
            ("LIB/net10.0/example.dll", "Duplicate package entry"),
            ("lib//net10.0/Example.dll", "Duplicate package entry"),
            (".nupkg.metadata", "Duplicate package entry"),
            ("lib/net10.0", "Conflicting package entry"),
            ("example.1.0.0.nupkg/child", "Conflicting package entry")
        })
        {
            Assert.Contains(error, Reject("validate-packages", new[] { Package(entry) }, marker));
            Assert.False(Path.Exists(marker));
            Assert.False(Path.Exists(PathOf("package")));
        }
    }

    [Fact]
    public void LockedPackageExtracts()
    {
        Invoke("extract", Package());
        Assert.Equal("fixture payload"u8.ToArray(), File.ReadAllBytes(PathOf("package/lib/net10.0/Example.dll")));
        Assert.Equal(File.ReadAllBytes(PathOf("example.nupkg")), File.ReadAllBytes(PathOf("package/example.1.0.0.nupkg")));
        Assert.False(File.Exists(PathOf("package/.example.1.0.0.nupkg.stage")));
    }

    [Fact]
    public void FailedExtractRemovesStagedArchive()
    {
        var request = Package();
        request["archiveSha256"] = new string('0', 64);
        Assert.Contains("locked archive hash", Reject("extract", request));
        Assert.False(File.Exists(PathOf("package/.example.1.0.0.nupkg.stage")));
        Assert.False(File.Exists(PathOf("package/example.1.0.0.nupkg")));
    }

    [Fact]
    public void HashAndIdentityFailClosed()
    {
        var request = Package();
        foreach (var (field, value, error) in new[]
        {
            ("archiveSha256", new string('0', 64), "locked archive hash"),
            ("contentHash", "eA==", "content hash"), ("contentHash", WrongHash, "locked content hash"),
            ("id", "Other", "identity differs")
        })
        {
            var bad = request.DeepClone();
            bad[field] = value;
            Assert.Contains(error, Reject("extract", bad));
        }
    }

    [Fact]
    public void TamperedArchiveCannotProduceValidation()
    {
        var request = Package();
        request["validationOutput"] = PathOf("validated.json");
        File.AppendAllText(PathOf("example.nupkg"), "tampered");
        Assert.Contains("locked archive hash", Reject("extract", request));
        Assert.False(Path.Exists(PathOf("validated.json")));
    }

    [Fact]
    public void ValidationOutputRequiresCompletePackageValidation()
    {
        var request = Package();
        var marker = PathOf("validated.json");
        request["validationOutput"] = marker;
        Invoke("extract", request);
        var validation = JsonNode.Parse(Read("validated.json"))!;
        foreach (var key in new[] { "archiveSha256", "contentHash" })
            Assert.True(JsonNode.DeepEquals(request[key], validation[key]));
        File.Delete(marker);
        request["id"] = "Other";
        Reject("extract", request);
        Assert.False(Path.Exists(marker));
    }

    [Fact]
    public void ZipTraversalIsRejected()
    {
        Assert.Contains("Unsafe logical path", Reject("extract", Package("../outside")));
        Assert.False(Path.Exists(PathOf("outside")));
    }

    [Fact]
    public void DuplicatePackageEntryIsRejected()
    {
        var request = Package("LIB/net10.0/example.dll");
        request["validationOutput"] = PathOf("validated.json");
        Assert.Contains("Duplicate package entry", Reject("extract", request));
        Assert.False(Path.Exists(PathOf("validated.json")));
    }

    [Fact]
    public void GeneratedPackageHasNoAcquiredHash()
    {
        var request = Package();
        request["generated"] = true;
        Reject("extract", request);
        request["archiveSha256"] = "";
        request["contentHash"] = "";
        Invoke("extract", request);
    }
}
