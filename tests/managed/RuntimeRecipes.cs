using System.Text.Json.Nodes;
using RulesMSBuild.ProjectSync;

public sealed class RuntimeRecipes : ToolFixture
{
    [Theory]
    [InlineData("10.0.0", 172, 54)]
    [InlineData("11.0.0", 181, 63)]
    public void ProductSelectionDrivesSync(string version, int count, int multiTarget)
    {
        var root = Path.Combine(Repository, "msbuild/source_runtime");
        var platform = Path.Combine(root, version, "linux-arm64");
        var recipe = Path.Combine(platform, "mappings.json");
        var outputs = Path.Combine(platform, "outputs.json");
        var common = Path.Combine(root, "mappings.json");
        var destination = PathOf("expanded.json");
        var projects = RuntimeMappings.Write(recipe, outputs, destination, common);
        var mapping = JsonNode.Parse(Read("expanded.json"))!;
        var entries = mapping["entryProperties"]!.AsObject();
        Assert.Equal(count, projects.Length);
        Assert.Equal(projects, entries.Select(entry => entry.Key));
        Assert.Equal(multiTarget, entries.Count(entry => entry.Value!["TargetFramework"] != null));
        Assert.True((bool)mapping["projectDefaults"]!["preparedRestore"]!);
        Assert.Equal("linux", (string?)mapping["projectDefaults"]!["properties"]!["TargetOS"]);
        Assert.Null(mapping["linux"]);
        var producers = JsonNode.Parse(File.ReadAllText(outputs))!.AsObject();
        foreach (var (key, _) in producers)
        {
            var parts = key.Split('|');
            var properties = entries[parts[0]]!;
            Assert.Equal("true", (string?)properties["BuildAllProjects"]);
            if (properties["TargetFramework"] is { } framework)
                Assert.Equal(parts[1], (string?)framework);
        }

        // A stale product lock must fail before qualification.
        producers.Remove(producers.First(row => entries[row.Key.Split('|')[0]]!["TargetFramework"] != null).Key);
        Write("missing.json", producers.ToJsonString());
        var error = Assert.Throws<InvalidDataException>(() => RuntimeMappings.Write(recipe, PathOf("missing.json"), destination, common));
        Assert.Contains("Missing multi-target producers", error.Message);
    }
}
