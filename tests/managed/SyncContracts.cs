public sealed class SyncContracts : ContractFixture
{
    [Theory]
    [InlineData("11.0.100", "11.0.101", null, true, true)]
    [InlineData("11.0.100", "11.0.101", "disable", true, false)]
    [InlineData("11.0.100", "11.0.100+local", "disable", true, false)]
    [InlineData("11.0.100", "11.0.200", "patch", true, false)]
    [InlineData("11.0.199", "11.0.200", "latestPatch", true, false)]
    [InlineData("11.0.199", "11.0.200", "LATESTFEATURE", false, true)]
    [InlineData("11.0.199", "11.0.198", "latestFeature", true, false)]
    [InlineData("11.0.100", "11.1.100", "latestFeature", true, false)]
    [InlineData("11.0.100", "12.0.100", "latestFeature", true, false)]
    [InlineData("11.0.100", "11.0.101-preview.1", "patch", false, false)]
    [InlineData("11.0.100", "11.0.101-preview.1", "patch", true, true)]
    [InlineData("11.0.101", "11.0.101-preview.1", "patch", true, false)]
    [InlineData("11.0.101-preview.2", "11.0.101-preview.10", "latestPatch", false, true)]
    [InlineData("11.0.101-preview.10", "11.0.101-preview.2", "latestPatch", false, false)]
    [InlineData("11.0.101-preview.1", "11.0.101", "latestPatch", false, true)]
    [InlineData("11.0.101", "11.0.101", "latestMajor", true, false)]
    public void WorkspaceSdkPolicy(string requested, string selected, string? policy, bool prerelease, bool accepted)
    {
        var sdk = new System.Text.Json.Nodes.JsonObject { ["version"] = requested, ["allowPrerelease"] = prerelease };
        if (policy != null) sdk["rollForward"] = policy;
        Write("global.json", $$"""{"sdk":{{sdk.ToJsonString()}}}""");
        bool Validate() => RulesMSBuild.ProjectSync.WorkspaceSdk.ValidateIfPresent(Root, selected);
        if (accepted) Assert.True(Validate());
        else Assert.Throws<InvalidDataException>(() => Validate());
    }

    [Fact]
    public void ResolvedBaseSdkAllowsRibbonCasing()
    {
        Assert.SkipUnless(File.Exists(Path.Combine(SelectedSdk, "Sdks/Microsoft.Net.Sdk/Sdk/Sdk.props")),
            "MSBuild must resolve the upstream Ribbon SDK spelling");
        Write(App, Project.Replace("Microsoft.NET.Sdk", "Microsoft.Net.Sdk"));
        Sync();
        Sync(flags: ["--check"]);
    }

    [Theory]
    [InlineData("Microsoft.Net.Sdk", true)]
    [InlineData("Microsoft.Net.Sdk.Web", false)]
    [InlineData("Microsoft.Net.Sdk.Other", false)]
    public void OnlyBaseSdkAllowsAlternateCasing(string sdk, bool supported)
    {
        // Inactive imports exercise declaration validation even on case-sensitive hosts.
        Write(App, Project.Replace("</Project>", $"""<Import Project="Sdk.targets" Sdk="{sdk}" Condition="false" /></Project>"""));
        var output = Sync(success: supported);
        if (!supported)
            Assert.Contains("requires a supported .NET SDK project", output);
    }

    [Theory]
    [InlineData("Build.PROJ")]
    [InlineData("Build.IlProj")]
    public void MixedCaseExtensionsStillRequireTheirSpecializedSdk(string entry)
    {
        Write(entry, Project);
        Assert.Contains("requires a supported .NET SDK project", Sync(entry: entry, success: false));
    }

    [Fact]
    public void AppliesMappingsWithoutChangingProjectPathCasing()
    {
        const string entry = "Mixed.CsProj";
        Write(entry, Project);
        Sync(Mapping(entry, new { compilerReferencesComplete = true, referenceBoundary = true }), entry: entry);
        Assert.True(First(entry)["CompilerReferencesComplete"]!.GetValue<bool>());
    }

    [Fact]
    public void DirectoryBuildImportUsesAuthoredSpelling()
    {
        const string authored = "Directory.Build.Props";
        const string imported = "Directory.Build.props";
        Write(authored, "<Project />");
        var distinct = !File.Exists(PathOf(imported));
        if (distinct)
        {
            Write(imported, "<Project />");
        }

        Sync();
        var inputs = Strings(First()["Inputs"]);
        Assert.Contains(authored, inputs);
        Assert.Equal(distinct, inputs.Contains(imported));
        Sync(flags: ["--check"]);

        using var scratch = new TemporaryFolder();
        GraphAction(MoveContract(scratch), scratch.At("report.json")).Check();
    }

    [Fact]
    public void RemovedBackendMappingsFail()
    {
        foreach (var field in new[] { "packages", "tests" })
            Assert.Contains("do not support", Sync(new Dictionary<string, object> { [field] = new { } }, success: false));
        foreach (var (field, value) in new Dictionary<string, object>
        {
            ["tools"] = Array.Empty<string>(),
            ["linuxWorker"] = true,
            ["outputMode"] = "reference",
            ["referencePack"] = ":pack"
        })
            Assert.Contains("explicit contract", Sync(Mapping(new Dictionary<string, object> { [field] = value }), success: false));
    }

    [Fact]
    public void MalformedMappingSectionsAndBindingsFailCleanly()
    {
        (string Mapping, string Message)[] cases =
        [
            ("null", "Expected an object for sync mappings"),
            ("""{"projects":null}""", "Expected a projects mapping object"),
            ("""{"projects":[]}""", "Expected a projects mapping object"),
            ("""{"projectDefaults":null}""", "projectDefaults must be an object"),
            ("""{"entryProperties":null}""", "Expected mapping objects"),
            ("""{"restoreReuseInputs":null}""", "do not support section"),
            ("""{"projects":{"App.csproj":null}}""", "Expected a project mapping object"),
            ("""{"projects":{"App.csproj":{"frameworkOverrides":{"net11.0":null}}}}""", "Null mapping entry")
        ];
        foreach (var (mapping, expected) in cases)
        {
            string error = Sync(mapping, success: false);
            Assert.Contains(expected, error);
            Assert.DoesNotContain("Object reference", error);
        }
    }

    [Fact]
    public void DuplicateAndAmbiguousKeysFail()
    {
        string[] cases =
        [
            """{"projects":{},"projects":{}}""",
            """{"projectDefaults":{"documents":{"App.csproj":{"sha256":"a","sha256":"b"}}}}""",
            """{"projects":{"App.csproj":{"frameworkOverrides":{"net11.0":{"inputItems":{"Extra":[],"Extra":[]}}}}}}""",
            """{"projectDefaults":{"properties":{"Flavor":"a","flavor":"b"}}}"""
        ];
        foreach (var mapping in cases)
            Assert.Contains("mapping", Sync(mapping, success: false), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProjectAndFrameworkDictionaryOverridesMatchExplicitContract()
    {
        string project = Project.Replace("</Project>", """<Target Name="Reviewed" /></Project>""");
        const string side = """<Project><Target Name="Side" /></Project>""";
        Write(App, project);
        Write(Targets, side);
        foreach (var name in new[] { "default.txt", "project.txt", "framework.txt" })
            Write(name, name);
        var inherited = new Dictionary<string, object>
        {
            [App] = Document(project, ["Reviewed"], ["default.txt"]),
            [Targets] = Document(side, ["Side"])
        };
        var selected = Document(project, ["Reviewed"], ["framework.txt"]);
        var overrides = new Dictionary<string, object> { [App] = selected };
        string[] empty = [];
        var mapping = new
        {
            projectDefaults = new { documents = inherited, inputItems = new { FirstInput = empty } },
            projects = new Dictionary<string, object>
            {
                [App] = new
                {
                    documents = new Dictionary<string, object> { [App] = Document(project, ["Reviewed"], ["project.txt"]) },
                    inputItems = new { SecondInput = empty },
                    frameworkOverrides = new Dictionary<string, object> { ["net11.0"] = new { documents = overrides } }
                }
            }
        };
        Sync(mapping);
        var expected = Snapshot();
        Sync(Mapping(new
        {
            documents = new Dictionary<string, object>(inherited) { [App] = selected },
            inputItems = new { FirstInput = empty, SecondInput = empty }
        }));
        Assert.Equal(expected, Snapshot());
        overrides[App] = new { inputs = new[] { "framework.txt" } };
        Assert.Contains("Custom document contract changed", Sync(mapping, success: false));
    }

    [Fact]
    public void InvalidPathsAndRestoreContractsFail()
    {
        Sync("""{"projects":{"../App.csproj":{}}}""", success: false);
        Sync(Mapping(new { restoreInputs = new[] { "props.xml" } }), success: false);
    }

    [Fact]
    public void OwnedPathsCannotBeOverridden()
    {
        foreach (var name in new[] { "NetCoreSdkRoot", "NETCoreSdkBundledVersionsProps", "PathMap", "RestoreSources" })
        {
            var properties = new Dictionary<string, string> { [name] = "/host" };
            Assert.Contains("declared inputs", Sync(new { projectDefaults = new { properties } }, success: false));
        }
    }

    [Fact]
    public void DocumentContractIsDigestBound()
    {
        string project = Project.Replace("</Project>", """<Target Name="Reviewed" /></Project>""");
        Write(App, project);
        var documents = new Dictionary<string, object> { [App] = Document(project, ["Reviewed"]) };
        var mapping = new { projectDefaults = new { documents } };
        Sync(mapping);
        var changed = System.Text.Json.JsonSerializer.SerializeToNode(documents[App])!;
        changed["sha256"] = new string('0', 64);
        documents[App] = changed;
        Sync(mapping, success: false);
    }

    [Fact]
    public void ExplicitDependencyCopiesPreserveOwnershipAndRequireReview()
    {
        AddLibrary();
        const string destination = "bin/$(Configuration)/net11.0/Library.dll";
        const string source = "Library/" + destination;
        var dependencyCopies = new Dictionary<string, string> { [destination] = source };
        var mapping = Mapping(new { referenceBoundary = true, dependencyCopies });
        Sync(mapping);
        var contract = Read(Contract);
        Assert.Equal(Source, First()["DependencyCopies"]![Destination]!.ToString());
        foreach (var (target, input) in new[]
        {
            ("../outside/Library.dll", source),
            (Destination, "bin/Release/net11.0/App.dll"),
            (Destination, "Library/bin/Release/net11.0/Library.pdb"),
            ("unowned/Library.dll", Source)
        })
        {
            dependencyCopies.Clear();
            dependencyCopies[target] = input;
            Sync(mapping, success: false);
            Assert.Equal(contract, Read(Contract));
        }
        Assert.Contains("reviewed reference boundary", Sync(Mapping(new { referenceBoundary = false, dependencyCopies }), success: false));
    }

    [Fact]
    public void CompleteCompilerInventoryRequiresReview()
    {
        Assert.Contains("reviewed reference boundary", Sync(Mapping(new { compilerReferencesComplete = true }), success: false));
        Sync(Mapping(new { compilerReferencesComplete = true, referenceBoundary = true }));
        Assert.Equal(10, Graph()["Version"]!.GetValue<int>());
        Assert.True(First()["CompilerReferencesComplete"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("""{"groups":{}}""")]
    [InlineData("""{"root":"//:missing","groups":{}}""")]
    public void ScopedGroupRejectsMissingRoot(string plan)
    {
        Write("group.json", plan);
        Prepare([App, "Program.cs"], PathOf("missing-root"), flags: ["--group-plan", PathOf("group.json"), "--contract-only"])
            .Reject("Missing root project group");
    }

    [Fact]
    public void ScopedGroupRequiresDeclaredProbeFiles()
    {
        Write("marker.tag", "");
        Write("group.json", """
            {"root":"//:app","groups":{"//:app":{
              "projects":{"App.csproj":{"frameworks":["net11.0"],"assembly":"App.dll","kind":"Exe"}},
              "sources":["App.csproj","Program.cs","marker.tag"],"deps":[]}}}
            """);
        ToolResult Probe(string directory, string marker, string before = "</PropertyGroup>")
        {
            Write(App, Project.Replace(before, marker + before));
            return Prepare([App, "Program.cs", "marker.tag"], PathOf(directory), bindings: """{"Inputs":[],"Packages":[]}""",
                release: false, flags: ["--group-plan", PathOf("group.json"), "--contract-only"]);
        }
        Probe("out-ok", "<!-- Exists('ignored.props') and $([System.IO.File]::Exists('ignored.props')) -->", "<PropertyGroup>").Check();
        Probe("out-probe", """
            <Marker>$([MSBuild]::GetPathOfFileAbove('marker.tag', '$(MSBuildThisFileDirectory)'))</Marker>
            <Enabled Condition="Exists('$(Marker)')">true</Enabled>
            """).Check();
        var contract = ReadJson("out-probe/" + Contract);
        Assert.Contains("marker.tag", Strings(Configuration(contract)["Inputs"]));
        Assert.NotNull(contract["DefinitionDigests"]!["marker.tag"]);
        Probe("out-missing", "<Marker>$([MSBuild]::GetPathOfFileAbove('absent.tag'))</Marker>").Reject("without filesystem probes");
        Probe("out-glob", """<Marker Condition="Exists('*.tag')">1</Marker>""").Reject("without filesystem probes");
        Probe("out-source", """<Marker Condition="Exists('Program.cs')">1</Marker>""").Reject("Use a non-.cs probe file");
        Probe("out-reassigned", """
            <Marker>missing.tag</Marker>
            <Enabled Condition="Exists('$(Marker)')">true</Enabled>
            <Marker>marker.tag</Marker>
            """).Reject("without filesystem probes");
        Probe("out-exists", """<Marker Condition="Exists('missing.props')">1</Marker>""").Reject("without filesystem probes");
        Probe("out-fn", "<Marker>$([System.IO.Path]::GetTempPath())</Marker>").Reject("without filesystem probes");
    }

    [Theory]
    [InlineData("OutputPath", "custom/net11.0")]
    [InlineData("BaseOutputPath", "custom/Release/net11.0")]
    public void ScopedGroupValidatesFinalOutputDirectory(string property, string directory)
    {
        Write(App, Project.Replace("</PropertyGroup>", $"<{property}>custom/</{property}></PropertyGroup>"));
        ToolResult Output(string output)
        {
            Write("group.json", """
                {"root":"//:app","groups":{"//:app":{
                  "projects":{"App.csproj":{"frameworks":["net11.0"],"assembly":"App.dll","kind":"Exe","output":"DIRECTORY"}},
                  "sources":["App.csproj","Program.cs"],"deps":[]}}}
                """.Replace("DIRECTORY", output));
            return Prepare([App, "Program.cs"], PathOf("custom-output"), flags: ["--group-plan", PathOf("group.json"), "--contract-only"]);
        }
        Output("incorrect").Reject("output metadata differs from MSBuild");
        Output(directory).Check();
        Assert.Contains(directory, Strings(Configuration(ReadJson("custom-output/" + Contract))["OutputDirectories"]));
    }
}
