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

    private const string Shared = "shared/Microsoft.NETCore.App/10.0.0";

    private JsonNode RuntimeRequest()
    {
        Write("A.dll", "owned assembly");
        Write("graph.json", """{"Version":3}""");
        Write("manifest", Entry("A.dll", Shared + "/A.dll"));
        return JsonSerializer.SerializeToNode(new
        {
            output = PathOf("runtime"),
            shared = Shared,
            frameworkName = "Microsoft.NETCore.App",
            version = "10.0.0",
            targetFramework = "net10.0",
            targetFrameworkMoniker = ".NETCoreApp,Version=v10.0",
            runtimeIdentifier = "linux-arm64",
            buildId = "source-commit",
            buildInfo = "source-runtime.json",
            graphContract = PathOf("graph.json"),
            managed = new Dictionary<string, object> { ["A.dll"] = new { project = "A.csproj", framework = "net10.0", path = "bin/A.dll" } },
            native = new { },
            provenance = new { sourceCommit = "source-commit" }
        })!;
    }

    [Fact]
    public void RuntimeLayoutMetadataUsesDeclaredProducersAndActualContract()
    {
        var request = RuntimeRequest();
        Invoke("runtime-layout", request, ManifestArgument);
        var shared = "runtime/" + Shared + "/";
        ExpectBytes("owned assembly", shared + "A.dll");
        var deps = JsonNode.Parse(Read(shared + "Microsoft.NETCore.App.deps.json"))!;
        var target = deps["runtimeTarget"]!["name"]!.GetValue<string>();
        var assets = deps["targets"]![target]!["Microsoft.NETCore.App.Runtime.linux-arm64/10.0.0"]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"A.dll":{}}"""), assets["runtime"]));
        Assert.Equal("source-commit\n10.0.0\n", Read(shared + ".version").ReplaceLineEndings("\n"));
        var info = JsonNode.Parse(Read("runtime/source-runtime.json"))!;
        Assert.True(JsonNode.DeepEquals(request["managed"], info["managed"]));
        Assert.Equal(Digest(PathOf("graph.json")), info["graphContractSha256"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("source-runtime.json")]
    [InlineData(Shared + "/Microsoft.NETCore.App.deps.json")]
    public void AssetOrderDoesNotChangeRuntimeDocuments(string file)
    {
        var request = RuntimeRequest();
        foreach (string output in new[] { "forward", "reverse" })
        {
            string[] names = output == "forward" ? ["a", "Z"] : ["Z", "a"];
            request["output"] = PathOf(output);
            request["managed"] = JsonSerializer.SerializeToNode(names.ToDictionary(name => name + ".dll",
                name => new { project = name + ".csproj", framework = "net10.0", path = "bin/" + name + ".dll" }));
            request["native"] = JsonSerializer.SerializeToNode(names.ToDictionary(name => name + ".so",
                name => new { label = "//:" + name, path = Shared + "/" + name + ".so" }));
            Invoke("runtime-layout", request, ManifestArgument);
        }
        Assert.Equal(File.ReadAllBytes(PathOf("forward", file)), File.ReadAllBytes(PathOf("reverse", file)));
        var document = JsonNode.Parse(Read("forward/" + file))!;
        var assets = document["runtimeTarget"]?["name"] is { } name
            ? document["targets"]![name.GetValue<string>()]!["Microsoft.NETCore.App.Runtime.linux-arm64/10.0.0"]!
            : document;
        Assert.Equal(new[] { "Z.so", "a.so" }, assets["native"]!.AsObject().Select(pair => pair.Key));
    }

    [Fact]
    public void WebRuntimeUsesMatchingCoreFramework()
    {
        var request = RuntimeRequest();
        const string shared = "shared/Microsoft.AspNetCore.App/10.0.0";
        request["shared"] = shared;
        request["frameworkName"] = "Microsoft.AspNetCore.App";
        Write("manifest", Entry("A.dll", shared + "/A.dll"));
        Invoke("runtime-layout", request, ManifestArgument);
        var options = JsonNode.Parse(Read("runtime/" + shared + "/Microsoft.AspNetCore.App.runtimeconfig.json"))!["runtimeOptions"]!;
        Assert.Equal("LatestPatch", options["rollForward"]!.GetValue<string>());
        Assert.Equal("Microsoft.NETCore.App", options["framework"]!["name"]!.GetValue<string>());
        Assert.Equal("10.0.0", options["framework"]!["version"]!.GetValue<string>());
    }

    [Fact]
    public void RuntimeMetadataRejectsConflictsAndEscapingNames()
    {
        var request = RuntimeRequest();
        var bad = request.DeepClone();
        bad["buildInfo"] = "../escape";
        Assert.Contains("Unsafe logical path", Reject("runtime-layout", bad, ManifestArgument));
        Assert.False(Path.Exists(PathOf("escape")));
        Write("conflict", "wrong metadata");
        Write("manifest", Entry("conflict", Shared + "/.version"));
        Assert.Contains("metadata conflicts", Reject("runtime-layout", request, ManifestArgument));
    }
}
