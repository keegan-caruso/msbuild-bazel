using System.Text.Json.Nodes;

public sealed class RestoreContracts : ContractFixture
{
    private const string Peer = "Peer/Peer.csproj";

    private string PrepareRoots(JsonNode contract, bool success = true)
    {
        using var scratch = new TemporaryFolder();
        var payload = scratch.At(Contract);
        var workspace = scratch.At("workspace");
        var prepared = scratch.At("prepared");
        File.WriteAllText(payload, contract.ToJsonString());
        foreach (var input in Strings(contract["Restore"]!["Inputs"]))
        {
            var target = Path.Combine(workspace, input);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(PathOf(input), target);
        }
        var result = Run(Dotnet, [GraphRunner, "prepare", workspace, payload, scratch.At("report.json"), prepared]);
        var output = result.Stdout + result.Stderr;
        Assert.True((result.Code == 0) == success, output);
        Assert.Equal(success, Directory.Exists(prepared));
        return output;
    }

    [Fact]
    public void MultipleRootsShareRestoreWalkAndKeepRootHooks()
    {
        AddLibrary("Library/**/*.cs;Peer/**/*.cs");
        Write(Peer, LibraryXml.Replace("</Project>", """<ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup></Project>"""));
        Write("Peer/Code.cs", "public class Peer {}");
        const string targets = """
            <Project>
            <Target Name="RestoreWalkProbe" BeforeTargets="_GenerateRestoreGraphProjectEntry">
            <Message Importance="high" Text="RESTORE_WALK: $(MSBuildProjectName)" />
            </Target>
            <Target Name="RestoreRootProbe" BeforeTargets="Restore">
            <Message Importance="high" Text="RESTORE_ROOT: $(MSBuildProjectName)" />
            </Target>
            </Project>
            """;
        Write(Targets, targets);
        var documents = new Dictionary<string, object> { [Targets] = Document(targets, ["RestoreWalkProbe", "RestoreRootProbe"]) };
        var mapping = new { projectDefaults = new { referenceBoundary = true, preparedRestore = true, documents } };
        string[] flags = [Peer, .. Qualify];
        foreach (var output in new[] { Sync(mapping, flags), PrepareRoots(Graph()) })
            foreach (var marker in new[] { "RESTORE_WALK: Library", "RESTORE_ROOT: App", "RESTORE_ROOT: Peer" })
                Assert.True(output.Split(marker).Length == 2, output);
        foreach (var project in new[] { App, Peer })
            EqualJson(LibraryReference, First(project)["CompilerReferences"]);
        Sync(mapping, [.. flags, "--check"]);
        Assert.False(Path.Exists(PathOf("obj")));
        Assert.False(Path.Exists(PathOf("Library/obj")));
    }

    [Fact]
    public void MultipleRestoreRootsKeepPropertiesAndFailAtomically()
    {
        Write(Peer, LibraryXml.Replace(Framework, Frameworks));
        Write("Peer/Code.cs", "public class Peer {}");
        Write(App, Project.Replace("</Project>", """<ItemGroup><Compile Remove="Peer/**" /></ItemGroup></Project>"""));
        Write("packages.lock.json", """{"version":1,"dependencies":{"net11.0":{}}}""");
        const string targets = """
            <Project>
            <Target Name="CheckRestoreProperties" BeforeTargets="Restore">
            <Error Condition="'$(RoundTrip)' != 'a;b,c%z'" Text="Lost property escaping" />
            <Error Condition="'$(MSBuildProjectName)' == 'Peer' and '$(RootOnly)' != 'peer'" Text="Lost root override" />
            <Error Condition="'$(MSBuildProjectName)' == 'App' and '$(RootOnly)' != 'app'" Text="Leaked root override" />
            <Error Condition="'$(MSBuildProjectName)' == 'Peer' and '$(TargetFramework)' != ''" Text="Restore lost authored frameworks" />
            <Error Condition="'$(MSBuildProjectName)' == 'App' and '$(RestoreLockedMode)' != 'true'" Text="Lost locked Restore" />
            <Error Condition="'$(MSBuildProjectName)' == 'Peer' and '$(RestoreLockedMode)' == 'true'" Text="Leaked locked Restore" />
            <Error Condition="'$(FailRestore)' == 'true'" Text="Deliberate root failure" />
            </Target>
            </Project>
            """;
        Write(Targets, targets);
        var peer = new Dictionary<string, string> { ["RootOnly"] = "peer" };
        var mapping = new
        {
            projectDefaults = new
            {
                referenceBoundary = true,
                preparedRestore = true,
                properties = new { RoundTrip = "a;b,c%z", RootOnly = "app" },
                documents = new Dictionary<string, object> { [Targets] = Document(targets, ["CheckRestoreProperties"]) }
            },
            entryProperties = new Dictionary<string, object> { [Peer] = peer }
        };
        string[] flags = [Peer, "--package-build", "--framework", "net11.0", "--resolve-references"];
        Sync(mapping, flags);
        var before = Snapshot();
        Sync(mapping, [.. flags, "--check"]);
        var contract = Graph();
        PrepareRoots(contract);
        contract["EntryProperties"]![Peer]!["FailRestore"] = "true";
        Assert.Contains("Deliberate root failure", PrepareRoots(contract, false));
        peer["FailRestore"] = "true";
        Assert.Contains("Deliberate root failure", Sync(mapping, flags, false));
        Assert.Equal(before, Snapshot());
        Assert.False(Path.Exists(PathOf("Peer/obj")));
    }
}
