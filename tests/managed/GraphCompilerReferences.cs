using System.Text.Json.Nodes;
using RulesMSBuild;

// Both controls compile against an authored API and run against the implementation.
public abstract class AuthoredApiFixture : GraphFixture
{
    protected const string GraphFile = "graph.generated.json";
    protected const string Producer = "P0/P0.csproj";
    protected const string Consumer = "P1/P1.csproj";
    protected const string Entry = "P2/P2.csproj";
    protected const string Api = "Api/Code.cs";
    protected const string Stub = "public class P0 { public static int Value() => throw null!; }";
    protected JsonObject Projects { get; } = [];
    readonly JsonObject defaults;
    readonly JsonObject mapping;
    readonly bool multiple;
    protected JsonNode Graph => JsonNode.Parse(Read(GraphFile))!;

    protected AuthoredApiFixture(bool multiple)
    {
        this.multiple = multiple;
        const string single = "<TargetFramework>net11.0</TargetFramework>";
        string frameworks = multiple ? "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>" : single;
        Write("Api/Api.csproj", $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>{frameworks}<AssemblyName>P0</AssemblyName><ProduceOnlyReferenceAssembly>true</ProduceOnlyReferenceAssembly></PropertyGroup></Project>""");
        Write(Api, Stub);
        Write(Producer, Read(Producer).Replace(single, frameworks).Replace("</Project>", """
            <PropertyGroup><ProduceReferenceAssembly>false</ProduceReferenceAssembly></PropertyGroup>
            <ItemGroup><ProjectReference Include="../Api/Api.csproj" ReferenceOutputAssembly="false" /></ItemGroup></Project>
            """));
        string suffix = "bin/$(Configuration)/" + (multiple ? "net11.0" : "$(TargetFramework)") + "/P0.dll";
        Write("Directory.Build.targets", $"""
            <Project><Target Name="UseAuthoredApi" AfterTargets="FindReferenceAssembliesForReferences" Condition="'$(MSBuildProjectName)' == 'P1' or '$(MSBuildProjectName)' == 'P2'">
              <ItemGroup>
                <ReferencePathWithRefAssemblies Remove="$(MSBuildThisFileDirectory)P0/{suffix}" />
                <ReferencePathWithRefAssemblies Include="$(MSBuildThisFileDirectory)Api/{suffix}" />
              </ItemGroup>
            </Target></Project>
            """);
        var review = new JsonObject
        {
            ["sha256"] = FileDigests.Sha256Lower(PathOf("Directory.Build.targets")),
            ["targets"] = new JsonArray("UseAuthoredApi"), ["tasks"] = new JsonArray(), ["inputs"] = new JsonArray()
        };
        defaults = new JsonObject { ["referenceBoundary"] = true, ["documents"] = new JsonObject { ["Directory.Build.targets"] = review } };
        mapping = new JsonObject { ["projectDefaults"] = defaults, ["projects"] = Projects };
    }

    protected JsonNode Review(string project) => Projects[project] = defaults.DeepClone();

    protected void Generate(string? error = null)
    {
        string? previous = error == null ? null : Read(GraphFile);
        Write("mapping.json", mapping.ToJsonString());
        List<string> args = [Runner, Root, SelectedSdk];
        if (multiple) args.Add(Producer);
        var result = Run(Dotnet, [.. args, Entry, "--mappings", PathOf("mapping.json")]);
        if (error == null) Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        else
        {
            Assert.NotEqual(0, result.Code);
            Assert.Contains(error, result.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(previous, Read(GraphFile));
        }
    }

    protected Dictionary<string, string> Fresh(int value)
    {
        Clean(true);
        Command(GraphRunner, "action", Root, PathOf(GraphFile), PathOf("report.json"));
        Assert.Equal(multiple ? 8 : 4, JsonNode.Parse(Read("report.json"))!["evaluatedProjects"]!.GetValue<int>());
        if (!multiple) Execute(value);
        else
        {
            // Private=false keeps P0 out of CopyLocal. Supply it only to this execution.
            using var app = new TemporaryFolder();
            foreach (var file in Directory.GetFiles(PathOf("P2/bin/Release/net11.0")))
                File.Copy(file, Path.Combine(app.Root, Path.GetFileName(file)));
            File.Copy(PathOf("P0/bin/Release/net11.0/P0.dll"), Path.Combine(app.Root, "P0.dll"), true);
            File.Delete(Path.Combine(app.Root, "P2.deps.json"));
            Assert.Equal(value.ToString(), Command(Path.Combine(app.Root, "P2.dll")));
        }
        return Snapshot();
    }

    protected void ChangeBody(int value, bool added = false) =>
        Write("P0/Code.cs", "public class P0 { public static int Value() => " + value + ";" + (added ? " public static int Added() => 4;" : "") + " }");

    protected string Reject(string mode)
    {
        File.Delete(PathOf("report.json"));
        var result = Run(Dotnet, [GraphRunner, mode, Root, PathOf(GraphFile), PathOf("report.json")]);
        Assert.NotEqual(0, result.Code);
        Assert.False(File.Exists(PathOf("report.json")));
        return result.Stdout + result.Stderr;
    }

    protected void CheckEdits(int version)
    {
        Generate();
        Assert.Equal(version, Graph["Version"]!.GetValue<int>());
        Fresh(2);
        Fresh(2);
        ChangeBody(3);
        EqualOutputs(Fresh(3), Fresh(3));
        if (multiple)
        {
            Write(Api, Stub[..^1] + "\n#if WINDOWS\npublic static int Unused() => throw null!;\n#endif\n}");
            EqualOutputs(Fresh(3), Fresh(3));
        }
        Write(Api, Read(Api).Replace("public class P0 {", "public class P0 { public static int Added() => throw null!;"));
        ChangeBody(3, true);
        EqualOutputs(Fresh(3), Fresh(3));
        if (!Projects.ContainsKey(Consumer)) Review(Consumer);
        Projects[Consumer]!["implementationDependencies"] = new JsonArray(Producer);
        Generate();
        Fresh(3);
        ChangeBody(4, true);
        EqualOutputs(Fresh(4), Fresh(4));

        string current = Read(GraphFile);
        var stale = Graph;
        stale["Version"] = version - 1;
        Write(GraphFile, stale.ToJsonString());
        if (multiple) Clean(true);
        Assert.Contains($"require graph contract version {version}", Reject(multiple ? "inspect" : "action"));
        Write(GraphFile, current);
    }

    protected void CheckComposition(int version)
    {
        Directory.CreateDirectory(PathOf("present"));
        defaults["inputDirectories"] = new JsonArray("present");
        defaults["temporaryDirectories"] = new JsonArray("$(IntermediateOutputPath)scratch");
        mapping["entryProperties"] = new JsonObject { [Entry] = multiple
            ? new JsonObject { ["Configuration"] = "Release" } : new JsonObject { ["FixtureDimension"] = "fixed" } };
        Generate();
        var graph = Graph;
        Assert.Equal(version, graph["Version"]!.GetValue<int>());
        Assert.Equal("present", Assert.Single(graph["InputDirectories"]!.AsArray())!.GetValue<string>());
        Assert.NotEmpty(graph["TemporaryDirectories"]!.AsArray());
        Assert.NotEmpty(graph["EntryProperties"]!.AsObject());
        Fresh(4);
        Fresh(4);
    }
}

public sealed class GraphCompilerReferences() : AuthoredApiFixture(false)
{
    [Fact]
    public void ProducerContractKeepsCompilerArtifactsSeparate()
    {
        Generate();
        Fresh(1);
        ChangeBody(2);
        Fresh(2);
        const string artifact = "Api/bin/$(Configuration)/$(TargetFramework)/P0.dll";
        var producer = Review(Producer);
        producer["compilerReference"] = artifact;
        CheckEdits(7);
        string current = Read(GraphFile);
        var missing = Graph;
        var projects = missing["Projects"]!;
        var config = projects[Producer]!["Configurations"]![0]!;
        Assert.Equal("Api/bin/Release/net11.0/P0.dll", config["CompilerReference"]!.GetValue<string>());
        const string absent = "Api/bin/Release/net11.0/absent.dll";
        config["CompilerReference"] = absent;
        projects["Api/Api.csproj"]!["Configurations"]![0]!["OutputFiles"]!.AsArray().Add(absent);
        Write(GraphFile, missing.ToJsonString());
        Clean(true);
        string error = Reject("action");
        Assert.Contains("absent.dll", error);
        Assert.Matches("Missing declared (output file|compiler reference)", error);
        Write(GraphFile, current);
        foreach (var (path, message) in new[] {
            ("Api/bin/Release/net11.0/P0.pdb", "configured managed DLL"),
            ("P2/bin/Release/net11.0/P2.dll", "producer dependency closure"),
            ("Api/bin/Release/net11.0/missing.dll", "producer dependency closure"),
            ("../outside.dll", "path"), ("/tmp/outside.dll", "path") })
        {
            producer["compilerReference"] = path;
            Generate(message);
        }
        producer["compilerReference"] = artifact;
        CheckComposition(7);
    }
}

public sealed class GraphConsumerReferences() : AuthoredApiFixture(true)
{
    [Fact]
    public void ConsumerSelectionRetainsCoordinationBuilds()
    {
        Write(Consumer, Read(Consumer).Replace("Include=\"../P0/P0.csproj\"", "Include=\"../P0/P0.csproj\" Private=\"false\""));
        Generate();
        Assert.Contains("Undeclared dependency copy", Reject("action"));
        Write(Entry, Read(Entry).Replace("</Project>", """<ItemGroup><ProjectReference Include="../P0/P0.csproj" Private="false" /></ItemGroup></Project>"""));
        Generate();
        Fresh(1);
        ChangeBody(2);
        Fresh(2);
        const string path = "Api/bin/$(Configuration)/net11.0/P0.dll";
        var references = new JsonObject { [Producer] = path, ["Api/Api.csproj"] = path };
        foreach (string name in new[] { Consumer, Entry })
            Review(name)["compilerReferences"] = references.DeepClone();
        CheckEdits(8);
        var consumer = Projects[Consumer]!;
        foreach (var (producer, artifact, message) in new[] {
            (Entry, "P2/bin/Release/net11.0/P2.dll", "producer dependency closure"),
            (Producer, "P2/bin/Release/net11.0/P2.dll", "producer dependency closure"),
            (Producer, "Api/bin/Release/net11.0/P0.pdb", "managed DLL consumer"),
            ("../P0.csproj", "Api/bin/Release/net11.0/P0.dll", "path") })
        {
            consumer["compilerReferences"] = new JsonObject { [producer] = artifact };
            Generate(message);
        }
        consumer["compilerReferences"] = references;
        consumer["referenceBoundary"] = false;
        Generate("reviewed reference boundary");
        consumer["referenceBoundary"] = true;
        CheckComposition(8);
    }
}
