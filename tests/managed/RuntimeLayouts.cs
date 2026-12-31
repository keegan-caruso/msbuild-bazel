using System.Text.Json;
using System.Text.Json.Nodes;

public sealed class RuntimeLayouts : ArtifactFixture
{
    private string ManifestArgument => "@" + PathOf("manifest");

    private string Entry(string source, string path) => JsonSerializer.Serialize(new { source = PathOf(source), path }) + "\n";

    [Fact]
    public void LayoutConflictsAreRejected()
    {
        Write("a", "first");
        Write("b", "second");
        Write("manifest", Entry("a", "file") + Entry("b", "file"));
        Assert.Contains("Conflicting", Reject("layout", new { output = PathOf("layout") }, ManifestArgument));

        // Large files (>64 KiB) use streamed chunk comparison.
        var large = new byte[100_000];
        Array.Fill(large, (byte)'A');
        File.WriteAllBytes(PathOf("large-a"), large);
        File.WriteAllBytes(PathOf("large-b"), large);
        Write("manifest", Entry("large-a", "large") + Entry("large-b", "large"));
        Invoke("layout", new { output = PathOf("layout-equal") }, ManifestArgument);
        Assert.Equal(large, File.ReadAllBytes(PathOf("layout-equal/large")));

        large[^1] = (byte)'B';
        File.WriteAllBytes(PathOf("large-b"), large);
        Assert.Contains("Conflicting", Reject("layout", new { output = PathOf("layout-diff") }, ManifestArgument));
    }

    [Fact]
    public void LayoutReceiptHashesTheDeclaredInputAtExecution()
    {
        Write("manifest", "");
        foreach (var value in new[] { "first", "second" })
        {
            Write("contract", value);
            var receipt = new
            {
                path = "meta/runtime-build.json",
                metadata = new { sourceCommit = "commit", graphContractSha256 = "stale" },
                sha256 = new { graphContractSha256 = PathOf("contract") }
            };
            Invoke("layout", new { output = PathOf(value), receipt }, ManifestArgument);
            var info = JsonNode.Parse(Read(value + "/meta/runtime-build.json"))!;
            Assert.Equal("commit", (string?)info["sourceCommit"]);
            Assert.Equal(Digest(PathOf("contract")), (string?)info["graphContractSha256"]);
        }
    }

    [Fact]
    public void LayoutReceiptRejectsConflictsAndEscapingNames()
    {
        Write("conflict", "wrong metadata");
        Write("manifest", Entry("conflict", "runtime-build.json"));
        object Request(string path) => new { output = PathOf("runtime"), receipt = new { path, metadata = new { }, sha256 = new { } } };
        Assert.Contains("Unsafe logical path", Reject("layout", Request("../escape"), ManifestArgument));
        Assert.False(Path.Exists(PathOf("escape")));
        Assert.Contains("Conflicting layout receipt", Reject("layout", Request("runtime-build.json"), ManifestArgument));
        ExpectBytes("wrong metadata", "runtime/runtime-build.json");
    }
}
