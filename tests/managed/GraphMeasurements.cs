using System.Text.Json.Nodes;

public sealed class GraphMeasurements : GraphFixture
{
    [Fact]
    public void RawGraphPreservesDuplicateReferenceRolesAndDependencyOrder()
    {
        using var driver = new TemporaryFolder();
        string raw = RawGraphFixture.RawDriver(driver);
        JsonNode Measure(string operation)
        {
            Write("contract.json", Contract.ToJsonString());
            Command(raw, Root, PathOf("contract.json"), operation, driver.At("report.json"));
            return JsonNode.Parse(File.ReadAllText(driver.At("report.json")))!;
        }

        var projects = Contract["Projects"]!.AsObject();
        foreach (var project in projects) project.Value!["ReferenceBoundary"] = true;
        Contract["Properties"]!["DisableTransitiveProjectReferences"] = "true";
        const string middle = "P1/P1.csproj";
        string original = Read(middle);
        foreach (string metadata in new[] { "", "ReferenceOutputAssembly=\"false\"", "OutputItemType=\"Probe\"", "Targets=\"Build\"" })
        {
            Write(middle, original.Replace("</Project>", $"""<ItemGroup><ProjectReference Include="../P0/./P0.csproj" {metadata} /></ItemGroup></Project>"""));
            var result = Measure("reference-work");
            Assert.True((bool)result["rolesEqual"]!);
            Assert.Equal(1, (int)result["duplicateAuthoredPaths"]!);
            Assert.Equal(3, (int)result["compiledNodes"]!);
            Assert.Equal(metadata.Length == 0 ? 0 : 1, (int)result["implementationReferences"]!);
        }
        Write(middle, original);

        void CheckOrder(int direct, int transitive)
        {
            foreach (var (disable, records) in new[] { ("true", direct), ("false", transitive) })
            {
                Contract["Properties"]!["DisableTransitiveProjectReferences"] = disable;
                var result = Measure("dependency-order");
                Assert.True((bool)result["orderEqual"]!);
                Assert.Equal(records, (int)result["orderedRecords"]!);
            }
        }
        CheckOrder(5, 6);
        const string entry = "P2/P2.csproj", leaf = "P0/P0.csproj";
        Write("Branch/Branch.csproj", original);
        Write("Branch/Code.cs", "public class Branch { public static int Value() => P0.Value(); }");
        Write(entry, Read(entry).Replace("</Project>", """<ItemGroup><ProjectReference Include="../Branch/Branch.csproj"/></ItemGroup></Project>"""));
        projects["Branch/Branch.csproj"] = JsonNode.Parse(projects[middle]!.ToJsonString().Replace("P1", "Branch"));
        Command("restore", PathOf(entry), "--source", Root, "-p:NuGetAudit=false");
        CheckOrder(9, 10);

        projects.Remove("Branch/Branch.csproj");
        Write(entry, Read(entry).Replace("""<ItemGroup><ProjectReference Include="../Branch/Branch.csproj"/></ItemGroup>""", ""));
        Write(leaf, Read(leaf).Replace("<TargetFramework>net11.0</TargetFramework>", "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>"));
        Contract["Version"] = 2;
        Contract["Entries"] = new JsonArray(leaf, entry);
        var producer = projects[leaf]!;
        producer["OutputDirectories"] = new JsonArray();
        producer["ReferenceBoundary"] = false;
        var configurations = new JsonArray();
        foreach (string framework in new[] { "", "net11.0", "net11.0-windows" })
            configurations.Add(new JsonObject
            {
                ["Properties"] = new JsonObject { ["TargetFramework"] = framework },
                ["Inputs"] = new JsonArray(),
                ["ReferenceBoundary"] = framework.Length > 0,
                ["OutputDirectories"] = framework.Length == 0 ? new JsonArray() : new JsonArray($"P0/bin/Release/{framework}", $"P0/obj/Release/{framework}")
            });
        producer["Configurations"] = configurations;
        var configured = Measure("dependency-order");
        Assert.True((bool)configured["orderEqual"]!);
        Assert.Equal(5, (int)configured["configuredNodes"]!);
        Assert.Equal(4, (int)configured["compiledNodes"]!);
        Assert.True((int)configured["coordinatorConsumers"]! > 0);
    }
}
