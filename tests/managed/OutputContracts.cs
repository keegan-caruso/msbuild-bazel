using System.Text.Json.Nodes;

public sealed class OutputContracts : ContractFixture
{
    [Fact]
    public void OptionalAssemblyProducts()
    {
        const string reference = "obj/Release/net11.0/ref/App.dll";
        foreach (var (properties, assembly, symbols) in new[]
        {
            ("", reference, "bin/Release/net11.0/App.pdb"),
            ("<ProduceReferenceAssembly>false</ProduceReferenceAssembly><DebugType>embedded</DebugType>", "", ""),
            ("<DebugType>none</DebugType>", reference, "")
        })
        {
            Write(App, Project.Replace("</PropertyGroup>", properties + "</PropertyGroup>"));
            Sync();
            Assert.Equal(new[] { assembly, symbols }, Strings(Declaration("project_artifacts")["App.csproj|net11.0"]));
        }
    }

    [Fact]
    public void RunfilesDefaultRequiresAFixedRuntime()
    {
        Sync();
        Assert.DoesNotContain("runfiles_extras", Read(Bzl));
        var xml = Project.Replace("<PropertyGroup>", "<PropertyGroup><UseAppHost>false</UseAppHost>");
        Write(App, xml);
        Sync();
        Assert.Contains("runfiles_extras", Read(Bzl));
        Write("data.txt", "content");
        Write(App, xml.Replace("</Project>", """<ItemGroup><None Update="data.txt" CopyToOutputDirectory="Always" /></ItemGroup></Project>"""));
        Sync();
        Assert.DoesNotContain("runfiles_extras", Read(Bzl));
    }

    [Theory]
    [InlineData("")]
    [InlineData("src/components/")]
    public void SandboxDefaultRequiresSeparateStandardProjectDirectories(string prefix)
    {
        Write(prefix + "Lib/Lib.csproj", LibraryXml);
        string app = prefix + "App/App.csproj";
        Write(app, Project.Replace("</Project>", """<ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup></Project>"""));
        Sync(entry: app);
        Assert.Contains("automatic_sandbox_inputs = sandbox_inputs == None", Read(Bzl));
        Write(app, Read(app).Replace("</PropertyGroup>", "<OutputPath>custom/</OutputPath></PropertyGroup>"));
        Sync(entry: app);
        Assert.DoesNotContain("automatic_sandbox_inputs", Read(Bzl));
    }

    private const string PartitionReferences = """{"App.csproj":["Library/Library.csproj"],"Library/Library.csproj":[]}""";

    [Fact]
    public void ExternalProjectsStaticRestoreEligibility()
    {
        AddLibrary(code: false);
        (bool Static, bool Batch) Eligible(object? mappings = null)
        {
            Sync(mappings);
            var graph = Graph().AsObject();
            bool Flag(string name) => graph.TryGetPropertyValue(name, out var flag) && flag!.GetValue<bool>();
            return (Flag("StaticGraphRestoreEligible"), Flag("BatchRestoreEligible"));
        }
        static object Settings(string key, string value) =>
            new { projectDefaults = new { properties = new Dictionary<string, string> { [key] = value } } };

        Assert.Equal((true, true), Eligible());
        EqualJson(PartitionReferences, Graph()["PartitionReferences"]);
        var original = Read(App);
        Write(App, original.Replace("<ProjectReference ", "<ProjectReference Private=\"true\" "));
        Assert.Equal((true, true), Eligible());
        Assert.False(Graph().AsObject().ContainsKey("PartitionReferences"));
        Write(App, original);
        var settings = Settings("DisableTransitiveProjectReferences", "true");
        Assert.Equal((true, true), Eligible(settings));
        Assert.Contains("reference_inputs = share_restore", Read(Bzl));
        Assert.DoesNotContain("automatic_sandbox_inputs", Read(Bzl));
        Write(Library, LibraryXml.Replace("</PropertyGroup>", "<ProduceReferenceAssembly>false</ProduceReferenceAssembly></PropertyGroup>"));
        Assert.Equal((true, true), Eligible(settings));
        Assert.DoesNotContain("reference_inputs = share_restore", Read(Bzl));
        Write(Library, LibraryXml);
        Assert.Equal((false, true), Eligible(Settings("RestoreUseStaticGraphEvaluation", "false")));
        Assert.Equal((false, false), Eligible(Settings("RestoreUseStaticGraphEvaluation", "true")));
        Assert.Equal((false, false), Eligible(Settings("RestoreIgnoreFailedSources", "true")));
        Assert.Equal((false, false), Eligible(Mapping(new { referenceBoundary = false })));
        Write(Library, LibraryXml.Replace("</PropertyGroup>", "<RestoreUseStaticGraphEvaluation>false</RestoreUseStaticGraphEvaluation></PropertyGroup>"));
        Assert.Equal((false, false), Eligible());
        Write(Library, LibraryXml);
        Write("Library/Directory.Build.props", "<Project />");
        Assert.Equal((false, false), Eligible());
    }

    [Fact]
    public void ExternalProjectsPreserveDefinitionAndSourceOwnership()
    {
        AddLibrary("Library/**");
        Sync();
        var declaration = Read(Bzl);
        JsonNode Field(string name) => JsonNode.Parse(declaration.Split("        " + name + " = ")[1].Split(" if entry_projects")[0])!;
        Assert.Contains("partitions = None", declaration);
        Assert.Contains("partitions = partitions,", declaration);
        Assert.Equal(new[] { App, Library }, Strings(Field("project_definitions")));
        EqualJson(PartitionReferences, Field("project_references"));
        Assert.Contains("Library/Code.cs", Strings(Field("project_inputs")[Library]));
        Assert.DoesNotContain("Library/Code.cs", Strings(Field("project_inputs")[App]));
        Write("Library/Code.cs", "public class Library { public int X => 2; }");
        Sync(flags: ["--check"]);
        const string uniformSignature = "def app_graph(name = \"app\", linux_stable_paths = None, target = \"Build\", profile_build = False, *, debug_source_root = \"\", retain_intermediates = False, split_outputs = False, entry_projects = [], external_projects = [], partitions = \"default\", share_restore = False, cache_restore = None, sandbox_inputs = None, runner = None):";
        Assert.Contains(uniformSignature, declaration);
        Assert.Contains("fail(\"cache_restore is not supported for this synchronized graph\")", declaration);
        Sync(Mapping(new { referenceBoundary = false }));
        var nonPartitionable = Read(Bzl);
        Assert.Contains(uniformSignature, nonPartitionable);
        Assert.Contains("fail(\"entry_projects and external_projects are not supported for this synchronized graph\")", nonPartitionable);
        Assert.Contains("fail(\"share_restore is not supported for this synchronized graph\")", nonPartitionable);
        Assert.Contains("fail(\"cache_restore is not supported for this synchronized graph\")", nonPartitionable);
        Assert.Contains("fail(\"sandbox_inputs is not supported for this synchronized graph\")", nonPartitionable);
        Assert.DoesNotContain("        external_projects = ", nonPartitionable);
        Assert.DoesNotContain("automatic_partitions = ", nonPartitionable);
    }

    [Fact]
    public void RuntimeCopiesRequireADeclaredProduct()
    {
        AddLibrary(xml: LibraryXml.Replace("</PropertyGroup>", "<DebugType>embedded</DebugType></PropertyGroup>"));
        Sync(Mapping(new { referenceBoundary = true }));
        EqualJson("""{"bin/Release/net11.0":["Library/bin/Release/net11.0/Library.dll"]}""", Declaration("runtime_copies"));
    }
}
