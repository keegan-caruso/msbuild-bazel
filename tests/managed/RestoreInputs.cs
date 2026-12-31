using System.Security.Cryptography;
using System.Text.Json;
using RulesMSBuild;

public sealed class RestoreInputs : InputFixture
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string name, string existing, nint securityAttributes);

    [Fact(SkipUnless = nameof(Windows), Skip = "Windows SDK import path regression")]
    public void LongSdkPathKeepsPackageResolutionAndOwnedLinkCleanup()
    {
        const string dependency = "Sdks/Microsoft.NET.Sdk/targets/Microsoft.PackageDependencyResolution.targets";
        var attributes = Directory.EnumerateFileSystemEntries(SDK, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.GetAttributes);
        var watched = new[] { "MSBuild.dll", dependency }.Select(name => Path.Combine(SelectedSdk, name))
            .ToDictionary(path => path, path => SHA256.HashData(File.ReadAllBytes(path)));
        using (var temp = new TemporaryFolder())
        {
            string managed = Directory.CreateDirectory(temp.At("managed-temp")).FullName;
            string declared = Path.Combine(temp.Root, new string('a', 64), new string('b', 64), new string('c', 64), "sdk-root");
            Directory.CreateDirectory(declared);
            foreach (var (source, mode) in attributes)
            {
                string target = Path.Combine(declared, Path.GetRelativePath(SDK, source));
                if (mode.HasFlag(FileAttributes.Directory))
                    Directory.CreateDirectory(target);
                else if (mode.HasFlag(FileAttributes.ReadOnly))
                {
                    // Clearing a hard link's read-only bit would mutate the declared SDK.
                    File.Copy(source, target);
                    File.SetAttributes(target, mode & ~FileAttributes.ReadOnly);
                }
                else if (!CreateHardLink(@"\\?\" + target, source, 0))
                    throw new System.ComponentModel.Win32Exception();
            }
            string selected = Path.Combine(declared, "sdk", SdkVersion);
            Assert.True(Path.Combine(selected, dependency).Length > 260);
            var result = Run(Dotnet, [Runner, Root, selected, App, .. Resolve],
                env: new Dictionary<string, string?> { ["DOTNET_ROOT"] = SDK, ["SystemTemp"] = managed, ["TEMP"] = managed, ["TMP"] = managed });
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            Assert.True((bool)Configuration(Graph())["CompilerReferencesComplete"]!);
            Assert.Empty(Directory.EnumerateFileSystemEntries(managed, "msbuild-view-*"));
            Assert.Empty(Directory.EnumerateFileSystemEntries(managed, "msb-*"));
        }
        foreach (var (path, mode) in attributes)
            Assert.Equal(mode, File.GetAttributes(path));
        foreach (var (path, digest) in watched)
            Assert.Equal(digest, SHA256.HashData(File.ReadAllBytes(path)));
    }

    [Fact]
    public void GraphIsTheOnlyDefault()
    {
        Sync();
        Assert.True(File.Exists(PathOf(Contract)));
        Assert.False(Path.Exists(PathOf("projects.generated.bzl")));
        Sync(flags: ["--check"]);
    }

    [Fact]
    public void OfflineRestoreDisablesAmbientMsbuildServer()
    {
        const string hook = """<Target Name="CheckServerIsolation" BeforeTargets="Restore"><Error Condition="'$(MSBUILDUSESERVER)' != '0'" Text="Restore must not use an ambient MSBuild server" /></Target>""";
        string project = Project.Replace("</Project>", hook + "</Project>");
        Write(App, project);
        var mapping = new { projectDefaults = new { documents = Documents(App, project, "CheckServerIsolation") } };
        Sync(mapping, ["--package-build"], env: new Dictionary<string, string?>
        {
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "true",
            ["MSBUILDUSESERVER"] = "1"
        });
    }

    [Fact]
    public void RestoreAndValidationResolveTheSameAssetsPath()
    {
        // The outer build retains the original spelling of ProjectAssetsFile.
        Write(App, Project.Replace("TargetFramework>", "TargetFrameworks>"));
        Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <ProjectAssetsFile>$(MSBuildProjectDirectory)/obj//project.assets.json</ProjectAssetsFile>
              </PropertyGroup>
            </Project>
            """);
        Sync();
        using var temp = new TemporaryFolder();
        File.Move(PathOf(Contract), temp.At(Contract));
        File.Delete(PathOf(Declaration));
        var result = Run(Dotnet, [GraphRunner, "action", Root, temp.At(Contract), temp.At("report.json")]);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
    }

    [Fact]
    public void SingleNodeRestoreAndQualification()
    {
        const string hook = """
            <Target Name="CheckNodes" BeforeTargets="Restore;CoreCompile">
              <Error Condition="'$(MSBuildNodeCount)' != '1'" Text="Expected a single MSBuild node" />
              <Error Condition="'$(RULES_MSBUILD_GRAPH_SINGLE_NODE)$(RULES_MSBUILD_GRAPH_ARGS)' != ''" Text="Runner option leaked into evaluation" />
              <Error Condition="'$(ProbeExpected)' == 'yes' and '$(ProbeValue)' != 'a = b'" Text="Missing graph property" />
            </Target>
            """;
        string project = Project.Replace("</Project>", hook + "</Project>");
        const string entry = "App/App.csproj";
        Directory.CreateDirectory(PathOf("App"));
        File.Delete(PathOf(App));
        File.Move(PathOf("Program.cs"), PathOf("App/Program.cs"));
        Write(entry, project);
        var mapping = new { projectDefaults = new { preparedRestore = true, documents = Documents(entry, project, "CheckNodes") } };
        var environment = new Dictionary<string, string?>
        {
            ["DOTNET_PROCESSOR_COUNT"] = "4",
            ["RULES_MSBUILD_GRAPH_SINGLE_NODE"] = "1",
            ["DOTNET_ROOT"] = SDK
        };
        Sync(mapping, Resolve, entry: entry, env: environment);
        environment["ProbeExpected"] = "yes";
        environment["RULES_MSBUILD_GRAPH_ARGS"] = """["-p:ProbeValue=first","/P:probevalue=second","-property:ProbeValue=third","/Property:PROBEVALUE=a = b"]""";
        foreach (string mode in new[] { "prepare", "action" })
        {
            using var temp = new TemporaryFolder();
            string workspace = temp.At("workspace");
            CopyTree(PathOf("App"), Path.Combine(workspace, "App"));
            List<string> args = [GraphRunner, mode, workspace, PathOf(Contract), temp.At("report.json")];
            if (mode == "prepare")
                args.Add(temp.At("output"));
            var result = Run(Dotnet, args, env: environment);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        }
    }

    [Fact]
    public void GraphRejectsInvalidArgumentsAndOwnedPropertiesBeforeRestore()
    {
        var contract = new GraphContract(GraphContract.MaxVersion, App, SdkVersion,
            new() { ["Configuration"] = "Release" }, [], new()
            {
                [App] = new([], [], Configurations: [new(new() { ["Flavor"] = "Test" }, [], [])])
            },
            ToolProperties: new() { ["CustomTool"] = ".graph-tools/custom/tool" },
            EntryProperties: new() { [App] = new() { ["EntryValue"] = "fixed" } });
        Write(Contract, JsonSerializer.Serialize(contract));
        void Reject(string argument, string message)
        {
            var env = new Dictionary<string, string?>
            {
                ["RULES_MSBUILD_GRAPH_ARGS"] = JsonSerializer.Serialize(new[] { argument })
            };
            var result = Run(Dotnet, [GraphRunner, "action", Root, PathOf(Contract), PathOf("report.json")], env: env);
            Assert.NotEqual(0, result.Code);
            Assert.Contains(message, result.Stderr);
        }
        Reject("-t:Clean", "Unsupported graph argument");
        Reject("-p:Missing", "Unsupported graph argument");
        Reject("/property:Bad Name=x", "Invalid graph property name");
        foreach (var name in new[] { "configuration", "CUSTOMTOOL", "entryValue", "Flavor", "pathmap", "restoreSources",
                     "MSBuildSDKsPath", "DeterministicTimestamp", "NuGetAudit", "BaseOutputPath" })
            Reject("-p:" + name + "=x", "Reserved or conflicting graph property");
    }

    [Fact]
    public void RetiredCacheEnvironmentDoesNotControlSync()
    {
        Sync();
        Sync(flags: ["--check"], env: new Dictionary<string, string?> { ["RULES_MSBUILD_PROJECT_CACHE_READ_ONLY"] = "yes" });
    }

    [Fact]
    public void ClosedStandardRestoreInfersConservativeInputsAndFalseDisablesIt()
    {
        string[] flags = ["--package-build"];
        Sync(flags: flags);
        var inputs = Strings(Graph()["Restore"]!["Inputs"]);
        Assert.Contains("Program.cs", inputs);
        Assert.Contains(App, inputs);
        string generated = Read(Declaration);
        Assert.Contains("Program.cs", generated.Split("prepared_restore = struct(")[1]);
        Sync(new { projectDefaults = new { preparedRestore = true } }, flags);
        Assert.DoesNotContain("Program.cs", Strings(Graph()["Restore"]!["Inputs"]));
        Assert.DoesNotContain("Program.cs", Read(Declaration).Split("prepared_restore = struct(")[1]);
        var disabled = new { preparedRestore = false };
        foreach (object mapping in new[] { new { projectDefaults = disabled }, Mapping(App, disabled) })
        {
            Sync(mapping, flags);
            Assert.False(Graph().AsObject().ContainsKey("Restore"));
        }
    }

    [Fact]
    public void InferredRestoreRetainsReviewedBuildOnlyInputContract()
    {
        using var temp = new TemporaryFolder();
        File.WriteAllText(temp.At("data.txt"), "build-only contents");
        Sync(flags: Manifest(temp, """
            {"inputs":[{"path":"data.txt","label":"@producer//:data","runfile":"data.txt","buildOnly":true}],"packages":[]}
            """, "--package-build"));
        var restore = Graph()["Restore"]!;
        Assert.Equal(["data.txt"], Strings(restore["BuildInputs"]));
        Assert.DoesNotContain("data.txt", Strings(restore["Inputs"]));
        Assert.Contains("Program.cs", Strings(restore["Inputs"]));
    }

    [Fact]
    public void AuthoredRestoreHooksRequireExplicitContracts()
    {
        const string hook = """<Target Name="BeforeRestore" BeforeTargets="Restore"><WriteLinesToFile File="hook.txt" Lines="owned" Overwrite="true" /></Target>""";
        foreach (string document in new[] { App, "Directory.Build.targets" })
        {
            Write(App, Project);
            string body = document == App ? Project.Replace("</Project>", hook + "</Project>") : "<Project>" + hook + "</Project>";
            Write(document, body);
            Sync(new { projectDefaults = new { documents = Documents(document, body, "BeforeRestore") } }, ["--package-build"]);
            Assert.False(Graph().AsObject().ContainsKey("Restore"));
            File.Delete(PathOf(document));
        }
    }
}
