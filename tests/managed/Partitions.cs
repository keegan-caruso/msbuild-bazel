using System.Text.Json;
using System.Text.Json.Nodes;

public sealed class Partitions : ToolFixture
{
    private const string Entry = "App/App.csproj";
    private const string Shared = "Shared/Shared.csproj";
    private const string Hot = "Leaf1_0/Leaf1_0.csproj";
    private const string Declaration = "graph.generated.bzl";
    private const string Prefix = "PROJECT_SYNC_PARTITIONS ";
    private readonly JsonObject settings = new()
    {
        ["projectDefaults"] = new JsonObject
        {
            ["referenceBoundary"] = true,
            ["properties"] = new JsonObject { ["DisableTransitiveProjectReferences"] = "true" }
        }
    };

    public Partitions()
    {
        WriteProject("App", "B", "A");
        WriteProject("B", "Shared");
        WriteProject("A", "Shared");
        WriteProject("Shared");
    }

    private void WriteProject(string name, params string[] children)
    {
        string references = string.Concat(children.Select(child => $"<ProjectReference Include=\"../{child}/{child}.csproj\"/>"));
        Write($"{name}/{name}.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup>{references}</ItemGroup></Project>
            """);
        Write($"{name}/Code.cs", $"public class {name} {{}}");
    }

    private JsonNode Fanout(int width = 6)
    {
        WriteProject("App", [.. Enumerable.Range(0, width).Select(i => $"Branch{i}")]);
        WriteProject("Shared");
        for (int i = 0; i < width; i++)
        {
            var leaves = Enumerable.Range(0, width).Select(j => $"Leaf{i}_{j}").ToArray();
            WriteProject($"Branch{i}", ["Shared", .. leaves]);
            foreach (string leaf in leaves)
                WriteProject(leaf);
        }
        return Report();
    }

    private string Sync(bool success, params string[] flags)
    {
        Json("mappings.json", settings);
        return DotnetRun([Runner, Root, SelectedSdk, Entry, "--mappings", "mappings.json", .. flags]).Check(success);
    }

    private JsonNode Report(params string[] flags)
    {
        var output = Sync(true, ["--partition-report", .. flags]);
        var row = output.Split('\n').First(line => line.StartsWith(Prefix, StringComparison.Ordinal));
        return JsonNode.Parse(row[Prefix.Length..])!;
    }

    private static void ExpectNull(JsonNode parent, string key)
    {
        Assert.True(parent.AsObject().TryGetPropertyValue(key, out var value), $"Missing {key}");
        Assert.Null(value);
    }

    private static void WithinCleanBudget(JsonNode plan, JsonNode baseline) =>
        Assert.True((long)plan["estimate"]!["clean"]! * 100 <= (long)baseline["clean"]! * 105);

    private static JsonObject Groups(JsonNode report) => report["plan"]!["groups"]!.AsObject();

    private static bool HasGroup(JsonNode report, params string[] members) =>
        Groups(report).Any(group => group.Value!.Deserialize<string[]>()!.SequenceEqual(members));

    private JsonObject SetProfile(JsonNode graph, string project, object costs)
    {
        var profile = new JsonObject
        {
            ["version"] = 1,
            ["graphId"] = (string)graph["graphId"]!,
            ["projects"] = new JsonObject { [project] = JsonSerializer.SerializeToNode(costs) }
        };
        settings["partitioning"] = new JsonObject { ["profile"] = profile };
        return profile;
    }

    [Fact]
    public void ReportMatchesBoundariesAndLeavesGenerationUnchanged()
    {
        Assert.DoesNotContain("PROJECT_SYNC_PARTITIONS", Sync(true));
        var data = Report("--check");
        Assert.True((bool)data["eligible"]!);
        Assert.Equal(1, (int)data["version"]!);
        Assert.DoesNotContain(Root, data.ToJsonString());
        var projects = data["projects"]!.AsArray().ToDictionary(p => (string)p!["path"]!, p => p!);
        Assert.Equal(projects.Keys.Order(StringComparer.Ordinal), projects.Keys);
        var app = projects[Entry];
        Assert.Equal(["A/A.csproj", "B/B.csproj"], app["references"]!.Deserialize<string[]>()!);
        Assert.Equal((3, 2, 0), ((int)app["dependencies"]!, (int)app["depth"]!, (int)app["consumers"]!));
        var leaf = projects[Shared];
        Assert.Equal((2, 1, 102), ((int)leaf["consumers"]!, (int)leaf["sourceCount"]!, (int)leaf["compileCost"]!));
        Assert.False((bool)leaf["needsImplementation"]!);
        Assert.True((bool)projects["B/B.csproj"]["needsImplementation"]!);
        Write("Shared/Code.cs", "public class Shared { private int x; }");
        var again = Report("--check");
        Assert.Equal(data["graphId"]!.GetValue<string>(), again["graphId"]!.GetValue<string>());
        Assert.True((long)again["projects"]!.AsArray().Last()!["sourceBytes"]! > (long)leaf["sourceBytes"]!);
        settings["projectDefaults"]!.AsObject().Remove("properties");
        var changed = Report();
        Assert.NotEqual(data["graphId"]!.GetValue<string>(), changed["graphId"]!.GetValue<string>());
        Assert.All(changed["projects"]!.AsArray(), p => Assert.False((bool)p!["needsImplementation"]!));
    }

    private void MultiTargetApp()
    {
        WriteProject("App", "Shared");
        Write(Entry, Read(Entry).Replace("<TargetFramework>net11.0</TargetFramework>",
            "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>"));
    }

    [Fact]
    public void MultiTargetDispatchSharesOneOwnerAndRetainsProducts()
    {
        MultiTargetApp();
        var report = Report();
        Assert.True((bool)report["eligible"]!);
        Assert.True(HasGroup(report, Entry));
        Assert.True(HasGroup(report, Shared));
        var projects = report["projects"]!.AsArray();
        Assert.Equal(2, projects.Count);
        Assert.Equal([Shared], projects.Single(p => (string?)p!["path"] == Entry)!["references"]!.Deserialize<string[]>()!);
        Assert.Contains(Entry + "|net11.0\"", Read(Declaration));
        Assert.Contains(Entry + "|net11.0-windows\"", Read(Declaration));
    }

    [Theory]
    [InlineData("GlobalPropertiesToRemove")]
    [InlineData("UndefineProperties")]
    public void RemovedGlobalPropertyKeepsTheCoordinator(string metadata)
    {
        MultiTargetApp();
        const string property = "DisableTransitiveProjectReferences";
        Write(Entry, Read(Entry).Replace("<ProjectReference ", $"<ProjectReference {metadata}=\"{property}\" "));
        var report = Report();
        var contract = ReadJson("graph.generated.json");
        Assert.Equal("true", (string?)contract["Properties"]![property]);
        var shared = contract["Projects"]![Shared]!["Configurations"]![0]!["Properties"]!.AsObject();
        Assert.False(shared.ContainsKey(property));
        Assert.False((bool)report["eligible"]!);
        Assert.DoesNotContain("automatic_partitions = ", Read(Declaration));
    }

    [Fact]
    public void MultiTargetExternalReferencesKeepTheFullGraph()
    {
        WriteProject("App", "Shared");
        Write(Shared, Read(Shared).Replace("<TargetFramework>net11.0</TargetFramework>",
            "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>"));
        var report = Report("--package-build", "--resolve-references");
        Assert.False((bool)report["eligible"]!);
        Assert.DoesNotContain("automatic_partitions = ", Read(Declaration));
    }

    [Fact]
    public void IneligibleGraphHasNoPartialReport()
    {
        settings["projectDefaults"]!["referenceBoundary"] = false;
        var data = Report();
        Assert.False((bool)data["eligible"]!);
        ExpectNull(data, "projects");
        ExpectNull(data, "graphId");
    }

    [Fact]
    public void AutomaticOwnershipIsTotalAndDeterministic()
    {
        ExpectNull(Report()["plan"]!, "groups");
        var report = Fanout();
        var plan = report["plan"]!;
        var groups = Groups(report);
        string generated = Read(Declaration);
        // A plan alone does not qualify an ordinary graph for cached Restore.
        Assert.Contains("partitions = None", generated);
        Assert.DoesNotContain("automatic_restore", generated);
        var declared = generated.Split("automatic_partitions = ")[1].Split('\n')[0].TrimEnd('\r', ',');
        EqualJson(groups, JsonNode.Parse(declared));
        Write("Shared/Code.cs", "public class Shared { int X() => 2; }");
        var edited = Report("--check");
        EqualJson(plan, edited["plan"]);
        Assert.Equal(generated, Read(Declaration));
        Assert.Equal(8, groups.Count);
        Assert.True(HasGroup(report, Shared));
        Assert.True(HasGroup(report, Entry));
        var owned = groups.SelectMany(group => group.Value!.Deserialize<string[]>()!);
        var projects = report["projects"]!.AsArray().Select(p => (string)p!["path"]!);
        Assert.Equal(projects.Order(StringComparer.Ordinal), owned.Order(StringComparer.Ordinal));
        Assert.True((double)plan["estimate"]!["score"]! < (double)plan["whole"]!["score"]!);
        WithinCleanBudget(plan, plan["whole"]!);
        WriteProject("App", [.. Enumerable.Range(0, 6).Reverse().Select(i => $"Branch{i}")]);
        EqualJson(edited, Report());
        settings["partitioning"] = new JsonObject { ["parallelism"] = 1 };
        Assert.Contains("stale", Sync(false, "--check"), StringComparison.OrdinalIgnoreCase);
        ExpectNull(Report()["plan"]!, "groups");
        Assert.DoesNotContain("automatic_partitions = ", Read(Declaration));
        settings["partitioning"] = new JsonObject { ["maxPartitions"] = 7 };
        ExpectNull(Report()["plan"]!, "groups");
    }

    [Fact]
    public void CompactNameCollisionKeepsBothOwners()
    {
        // Both paths have SHA-256 prefix 2d5b.
        WriteProject("App", "Branch93", "Branch352");
        WriteProject("Branch93");
        WriteProject("Branch352");
        settings["partitioning"] = JsonNode.Parse("""{"pinnedGroups":{"entry":["App/App.csproj"]}}""");
        var report = Report();
        var groups = Groups(report);
        Assert.Equal(3, groups.Count);
        Assert.True(groups.ContainsKey("auto_2d5b"));
        Assert.True(HasGroup(report, "Branch93/Branch93.csproj"));
        Assert.True(HasGroup(report, "Branch352/Branch352.csproj"));
        WriteProject("App", "Branch352", "Branch93");
        EqualJson(groups, Groups(Report()));
    }

    [Fact]
    public void PinsAreExactAndStable()
    {
        settings["partitioning"] = JsonNode.Parse("""{"pinnedGroups":{"core":["B/B.csproj","A/A.csproj"]}}""");
        var plan = Report()["plan"]!;
        Assert.Equal("pinned", (string?)plan["reason"]);
        Assert.Equal(["A/A.csproj", "B/B.csproj"], plan["groups"]!["core"]!.Deserialize<string[]>()!);
        Assert.Equal(3, plan["groups"]!.AsObject().Count);
        EqualJson(plan, Report("--check")["plan"]);
        Assert.Contains("\"core\":[\"A/A.csproj\",\"B/B.csproj\"]", Read(Declaration));
    }

    [Fact]
    public void FailClosedPinsAndOptions()
    {
        var invalid = JsonNode.Parse("""
            [
              null, {"extra":1}, {"maxPartitions":0}, {"parallelism":129},
              {"maxProjectsPerPartition":-1}, {"pinnedGroups":null},
              {"pinnedGroups":{"bad.name":["A/A.csproj"]}},
              {"pinnedGroups":{"auto_bad":["A/A.csproj"]}},
              {"pinnedGroups":{"core":["A/A.csproj"],"dup":["A/A.csproj"]}},
              {"pinnedGroups":{"core":["Missing.csproj"]}},
              {"pinnedGroups":{"core":[]}},
              {"pinnedGroups":{"cycle":["App/App.csproj","Shared/Shared.csproj"]}},
              {"maxPartitions":1,"pinnedGroups":{"core":["Shared/Shared.csproj"]}}
            ]
            """)!.AsArray();
        foreach (var value in invalid)
        {
            settings["partitioning"] = value?.DeepClone();
            Sync(false);
        }
        Assert.False(Path.Exists(PathOf(Declaration)));
    }

    [Fact]
    public void NonLibraryCannotBeExternal()
    {
        Write(Shared, Read(Shared).Replace("</PropertyGroup>", "<OutputType>Exe</OutputType></PropertyGroup>"));
        settings["partitioning"] = JsonNode.Parse("""{"pinnedGroups":{"exe":["Shared/Shared.csproj"]}}""");
        Assert.Contains("library split", Sync(false, "--partition-report"));
    }

    [Fact]
    public void SmallGraphUsesExplicitMeasurementsWithinCleanBudget()
    {
        var baseline = Fanout(4);
        ExpectNull(baseline["plan"]!, "groups");
        var profile = SetProfile(baseline, Hot, new { bodyEdits = 5000, apiEdits = 0 });
        profile["setupCost"] = 100;
        var measured = Report();
        Assert.True(HasGroup(measured, Hot));
        var plan = measured["plan"]!;
        WithinCleanBudget(plan, plan["whole"]!);
        Assert.True((long)plan["estimate"]!["edit"]! < (long)plan["whole"]!["edit"]!);
        EqualJson(plan, Report("--check")["plan"]);
        settings["partitioning"]!["maxPartitions"] = 1;
        ExpectNull(Report()["plan"]!, "groups");
        settings["partitioning"]!["maxPartitions"] = 64;
        profile["setupCost"] = 10000;
        ExpectNull(Report()["plan"]!, "groups");
    }

    [Fact]
    public void HotProfileIsolatesAPrivateLeafAndPreservesPins()
    {
        var graph = Fanout(8);
        var profile = SetProfile(graph, Hot, new { bodyEdits = 5000, apiEdits = 0, compileCost = 115 });
        Assert.Contains("stale", Sync(false, "--check"), StringComparison.OrdinalIgnoreCase);
        var optimized = Report();
        Assert.Equal("profile isolation", (string?)optimized["plan"]!["reason"]);
        Assert.True((bool)optimized["plan"]!["profiled"]!);
        Assert.False(HasGroup(graph, Hot));
        Assert.True(HasGroup(optimized, Hot));
        EqualJson(optimized, Report("--check"));
        EqualJson(graph["graphId"], optimized["graphId"]);
        var costs = profile["projects"]![Hot]!;
        costs["bodyEdits"] = 9;
        EqualJson(Groups(graph), Groups(Report()));
        costs["bodyEdits"] = 5000;
        const string sibling = "Leaf1_1/Leaf1_1.csproj";
        settings["partitioning"]!["pinnedGroups"] = new JsonObject { ["pair"] = new JsonArray(Hot, sibling) };
        Assert.Equal([Hot, sibling], Groups(Report())["pair"]!.Deserialize<string[]>()!);
    }

    [Fact]
    public void ApiEditsKeepLeafAndConsumerTogether()
    {
        var graph = Fanout(8);
        SetProfile(graph, Hot, new { apiEdits = 500 });
        var optimized = Report();
        var plan = optimized["plan"]!;
        Assert.Equal("profile pair", (string?)plan["reason"]);
        Assert.True(HasGroup(optimized, "Branch1/Branch1.csproj", Hot));
        Assert.True(HasGroup(optimized, [.. Enumerable.Range(1, 7).Select(i => $"Leaf1_{i}/Leaf1_{i}.csproj")]));
        EqualJson(plan, Report("--check")["plan"]);
        WithinCleanBudget(plan, graph["plan"]!["estimate"]!);
        settings["partitioning"]!["maxPartitions"] = Groups(graph).Count;
        EqualJson(Groups(graph), Groups(Report()));
    }

    [Fact]
    public void HotProfileRespectsTheRegularCleanBudget()
    {
        var graph = Fanout();
        var profile = SetProfile(graph, Hot, new { bodyEdits = 5000 });
        // At the default setup cost splitting this leaf would exceed the 5% clean budget.
        EqualJson(Groups(graph), Groups(Report()));
        profile["setupCost"] = 100;
        Assert.True(HasGroup(Report(), Hot));
    }

    [Fact]
    public void ExplicitCostsAndInvalidProfiles()
    {
        var report = Report();
        var profile = SetProfile(report, "A/A.csproj", new { compileCost = 7 });
        profile["setupCost"] = 10;
        Assert.Equal(10 + 7 + 3 * 102, (int)Report()["plan"]!["whole"]!["clean"]!);

        var partitioning = settings["partitioning"]!;
        foreach (JsonNode? invalid in new JsonNode?[] { null, new JsonObject() })
        {
            partitioning["profile"] = invalid;
            Sync(false);
        }
        var changes = JsonNode.Parse("""
            [
              {"version":2,"Version":1}, {"version":2}, {"graphId":"stale"},
              {"unknown":10}, {"setupCost":0}, {"externalCost":-1},
              {"projects":{"stale":{}}}, {"projects":{"A/A.csproj":null}},
              {"projects":{"A/A.csproj":{"bodyEdits":-1}}},
              {"projects":{"A/A.csproj":{"apiEdits":1000001}}},
              {"projects":{"A/A.csproj":{"compileCost":0}}}
            ]
            """)!.AsArray();
        var zeroEdits = report["projects"]!.AsArray().ToDictionary(
            project => (string)project!["path"]!, _ => new { apiEdits = 0, bodyEdits = 0 });
        changes.Add(new JsonObject { ["projects"] = JsonSerializer.SerializeToNode(zeroEdits) });
        foreach (var change in changes)
        {
            var invalid = profile.DeepClone();
            foreach (var (key, value) in change!.AsObject())
                invalid[key] = value?.DeepClone();
            partitioning["profile"] = invalid;
            Sync(false);
        }
        partitioning["profile"] = profile;
        WriteProject("App", "A");
        Assert.Contains("graphId", Sync(false));
    }

    [Fact]
    public void ProfileConversionAndValidation()
    {
        // Calibrate on a real synchronized graph with host-independent synthetic timings.
        var graph = Fanout(8);
        var groups = Groups(graph);
        graph["benchmarkGroups"] = groups.DeepClone();
        Json("graph.json", graph);
        var actions = groups.Select(pair =>
        {
            var members = pair.Value!.Deserialize<string[]>()!;
            int count = members.Length;
            int external = members is [Entry] ? graph["projects"]!.AsArray().Count - 1 : count > 1 ? 1 : 0;
            return new
            {
                target = pair.Key,
                compilerTasks = count,
                executionSeconds = count * 0.12,
                actionSeconds = 0.42 + count * 0.12 + 0.009 * external,
                externalCount = external
            };
        }).ToArray();
        Write("seed.profile.gz", "");
        Json("seed.json", new { actions });
        Json("edits.json", new JsonObject { [Hot] = new JsonObject { ["bodyEdits"] = 5000 } });
        JsonObject Calibrate() => PartitionProfile.Calibrate(Root, PathOf("edits.json"));
        var profile = Calibrate();
        Assert.Equal(420, (int)profile["setupCost"]!);
        Assert.Equal(9, (int)profile["externalCost"]!);
        Assert.Equal(120, (int)profile["projects"]![Entry]!["compileCost"]!);
        settings["partitioning"] = new JsonObject { ["profile"] = profile };
        Assert.Equal("profile isolation", (string?)Report()["plan"]!["reason"]);
        Write("edits.json", """{"unknown":{"apiEdits":1}}""");
        Assert.Throws<InvalidDataException>(() => Calibrate());
        Write("edits.json", "{}");
        Json("seed.json", new { actions = actions[1..] });
        Assert.Throws<InvalidDataException>(() => Calibrate());
    }
}
