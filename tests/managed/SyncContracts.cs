using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

public sealed class SyncContracts : SyncFixture
{
    private const string App = "App.csproj";
    private const string Bzl = "graph.generated.bzl";
    private const string Contract = "graph.generated.json";
    private const string Sources = "LongDirectoryPrefix/Sources";
    private const string FirstSource = Sources + "/Source00.cs";
    private const string Pattern = Sources + "/*.cs";
    private const string Package = "exports_files([])";
    private const string RemoveFirst = """<Compile Remove="LongDirectoryPrefix/Sources/Source00.cs" />""";
    private const string Framework = "<TargetFramework>net11.0</TargetFramework>";
    private const string Frameworks = "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>";

    [Fact]
    public void ResolvedBaseSdkAllowsRibbonCasing()
    {
        Assert.SkipUnless(File.Exists(Path.Combine(SDK, "sdk/11.0.100/Sdks/Microsoft.Net.Sdk/Sdk/Sdk.props")),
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

    private void SourceGroup()
    {
        Directory.CreateDirectory(PathOf(Sources));
        for (int i = 0; i < 40; i++)
            Write($"{Sources}/Source{i:00}.cs", $"public class Source{i:00} {{}}");
    }

    private JsonArray Configurations(string project = App) => Graph()["Projects"]![project]!["Configurations"]!.AsArray();
    private JsonNode First(string project = App) => Configurations(project)[0]!;
    private static string[] Strings(JsonNode? array) => array!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
    private static object Globs(params string[] patterns) => new { projectDefaults = new { compileGlobs = patterns } };
    private static object Prepared(string pattern) => new { projectDefaults = new { preparedRestore = true, compileGlobs = new[] { pattern } } };
    private void Delete(string file) => File.Delete(PathOf(file));
    private void Move(string source, string target) => File.Move(PathOf(source), PathOf(target));
    private void LinkFirst()
    {
        Move(FirstSource, Sources + "/source.txt");
        File.CreateSymbolicLink(PathOf(FirstSource), "source.txt");
    }

    private void MultiFrameworkGroup()
    {
        SourceGroup();
        Write(App, Project.Replace(Framework, Frameworks).Replace("</Project>",
            $"""<ItemGroup Condition="&apos;$(TargetFramework)&apos; == &apos;net11.0&apos;">{RemoveFirst}</ItemGroup></Project>"""));
    }

    private Dictionary<string, JsonNode> Variants() => Configurations().ToDictionary(
        x => x!["Properties"]!["TargetFramework"]?.ToString() ?? "", x => x!);

    private byte[][] Snapshot() => [File.ReadAllBytes(PathOf(Bzl)), File.ReadAllBytes(PathOf(Contract))];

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

        using var scratch = new Scratch();
        var payload = scratch.FilePath(Contract);
        File.Move(PathOf(Contract), payload);
        Delete(Bzl);
        var result = Run(Dotnet, [GraphRunner, "action", Root, payload, scratch.FilePath("report.json")]);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
    }

    [Fact]
    public void GlobsCompactPrefixesWithPinnedMembership()
    {
        SourceGroup();
        Sync();
        var generated = Read(Bzl);
        Assert.Contains($"\"{Pattern}\"", generated);
        Assert.Contains("\"Source00.cs\"", generated);
        Assert.DoesNotContain($"\"{FirstSource}\"", generated);
        Assert.Contains(FirstSource, Strings(First()["Inputs"]));
        Sync(flags: ["--check"]);
        Move(FirstSource, Sources + "/Renamed.cs");
        var error = Sync(flags: ["--check"], success: false);
        Assert.Contains("stale", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Added " + Sources + "/Renamed.cs", error);
        Assert.Contains("Removed " + FirstSource, error);
        Assert.Contains("bazel run //:sync", error);
        Sync();
    }

    [Fact]
    public void GlobFallbacksPreservePackageRejection()
    {
        void CheckFallback()
        {
            Sync();
            Assert.DoesNotContain("sync_source_globs", Read(Bzl));
        }

        CheckFallback();
        SourceGroup();
        Write(App, Project.Replace("</Project>", $"<ItemGroup>{RemoveFirst}</ItemGroup></Project>"));
        CheckFallback();
        Write(App, Project);
        Write(Sources + "/.Hidden.cs", "public class Hidden {}");
        CheckFallback();
        Delete(Sources + "/.Hidden.cs");
        foreach (var boundary in new[] { "LongDirectoryPrefix/BUILD", "LongDirectoryPrefix/BUILD.bazel" })
        {
            Write(boundary, Package);
            Assert.Contains("root Bazel package", Sync(success: false));
            Delete(boundary);
        }
        LinkFirst();
        CheckFallback();
    }

    [Fact]
    public void GlobsPreserveConfigurationSpecificInputSets()
    {
        MultiFrameworkGroup();
        Sync();
        Assert.Contains($"\"{Pattern}\"", Read(Bzl));
        var variants = Variants();
        Assert.DoesNotContain(FirstSource, Strings(variants["net11.0"]["Inputs"]));
        Assert.Contains(FirstSource, Strings(variants["net11.0-windows"]["Inputs"]));
    }

    [Fact]
    public void ReviewedCompileGlobsKeepGeneratedFilesStable()
    {
        SourceGroup();
        var mappings = Prepared(Pattern);
        Sync(mappings);
        var before = Snapshot();
        Assert.Equal(11, Graph()["Version"]!.GetValue<int>());
        Assert.False(Graph()["Restore"]!.AsObject().ContainsKey("BuildInputs"));
        var selected = First();
        Assert.Equal(new[] { Pattern }, Strings(selected["CompileGlobs"]));
        Assert.DoesNotContain(Strings(selected["Inputs"]), path => path.StartsWith("LongDirectoryPrefix/", StringComparison.Ordinal));
        Assert.Contains($"compile_globs = [\"{Pattern}\"]", Read(Bzl));
        Write(Sources + "/Added.cs", "public class Added {}");
        Sync(mappings, ["--check"]);
        Move(Sources + "/Added.cs", Sources + "/Renamed.cs");
        Sync(mappings, ["--check"]);
        foreach (var file in Directory.GetFiles(PathOf(Sources), "*.cs"))
            File.Delete(file);
        Directory.Delete(PathOf(Sources));
        Sync(mappings, ["--check"]);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void RootCompileGlobTracksNewSourcesWithoutResync()
    {
        var mappings = Prepared("*.cs");
        Write("BUILD.bazel", Package);
        Sync(mappings);
        Write("Extra.cs", "public class Extra {}");
        Sync(mappings, ["--check"]);
    }

    [Fact]
    public void CompileGlobsRequireExactAuthoredCompileOnlySets()
    {
        SourceGroup();
        var mappings = Globs(Pattern);
        foreach (var item in new[] { RemoveFirst, """<AdditionalFiles Include="LongDirectoryPrefix/Sources/*.cs" />""" })
        {
            Write(App, Project.Replace("</Project>", $"<ItemGroup>{item}</ItemGroup></Project>"));
            Assert.Contains("Compile-only", Sync(mappings, success: false));
        }
        Write(App, Project);
        Write(Sources + "/.Hidden.cs", "public class Hidden {}");
        Assert.Contains("Compile-only", Sync(mappings, success: false));
        Delete(Sources + "/.Hidden.cs");
        LinkFirst();
        Assert.Contains("Compile-only", Sync(mappings, success: false));
        Delete(FirstSource);
        Write(FirstSource, "public class Source00 {}");
        foreach (var pattern in new[] { "../*.cs", "LongDirectoryPrefix/**/Nested/*.cs", "obj/*.cs", "LongDirectoryPrefix/Source?.cs" })
            Assert.Contains("workspace-relative", Sync(Globs(pattern), success: false));
        Assert.Contains("distinct", Sync(Globs("*.cs", "*.cs"), success: false));
    }

    [Fact]
    public void RecursiveCompileGlobsTrackNewDirectories()
    {
        SourceGroup();
        var mappings = Prepared("LongDirectoryPrefix/**/*.cs");
        Sync(mappings);
        var before = Snapshot();
        const string nested = Sources + "/New/Deep";
        const string moved = "LongDirectoryPrefix/Moved";
        Directory.CreateDirectory(PathOf(nested));
        Write(nested + "/Added.cs", "public class Added {}");
        Sync(mappings, ["--check"]);
        Directory.CreateDirectory(PathOf(moved));
        Move(nested + "/Added.cs", moved + "/Renamed.cs");
        Sync(mappings, ["--check"]);
        Delete(moved + "/Renamed.cs");
        Directory.Delete(PathOf(moved));
        Sync(mappings, ["--check"]);
        Assert.Equal(before, Snapshot());
        Write(nested + "/BUILD.bazel", Package);
        Assert.Contains("Bazel package", Sync(mappings, success: false));
        Delete(nested + "/BUILD.bazel");
        Directory.Delete(PathOf(nested));
        Directory.CreateSymbolicLink(PathOf(nested), PathOf(Sources));
        Assert.Contains("directory link", Sync(mappings, success: false));
    }

    [Fact]
    public void RootRecursiveGlobExcludesOutputAndHiddenDirectories()
    {
        Write("BUILD.bazel", Package);
        Write(App, Project.Replace("</Project>", """<ItemGroup><Compile Remove="bazel-*/**/*.cs" /></ItemGroup></Project>"""));
        Write("bazel-Named.cs", "public class BazelNamed {}");
        var mappings = Globs("**/*.cs");
        Sync(mappings);
        foreach (var directory in new[] { "bin", "obj", ".hidden" })
        {
            Directory.CreateDirectory(PathOf(directory));
            Write(directory + "/Ignored.cs", "#error Ignored");
        }
        Directory.CreateSymbolicLink(PathOf("bazel-output"), PathOf("bin"));
        Sync(mappings, ["--check"]);
        Write(App, Read(App).Replace("</PropertyGroup>", "<BaseIntermediateOutputPath>generated/</BaseIntermediateOutputPath></PropertyGroup>"));
        Assert.Contains("owned output", Sync(mappings, success: false));
    }

    [Fact]
    public void RecursiveGlobsPreserveBazelPrefixedSourceFilesInPrivateViews()
    {
        Write("bazel-Named.cs", "public class BazelNamed {}");
        Write("inputs.json", """{"inputs":[],"packages":[],"packageLock":null}""");
        var mappings = Globs("**/*.cs");
        string[] flags = ["--inputs", PathOf("inputs.json"), "--runfiles", Root];
        Sync(mappings, flags);
        Sync(mappings, [.. flags, "--check"]);
        Sync(mappings, [.. flags, "--package-build"]);
        Sync(mappings, [.. flags, "--package-build", "--check"]);
    }

    [Fact]
    public void PrivateViewRejectsDanglingDirectoryLinks()
    {
        Write("inputs.json", """{"inputs":[],"packages":[],"packageLock":null}""");
        Directory.CreateSymbolicLink(PathOf("dangling"), PathOf("missing"));
        string[] flags = ["--inputs", PathOf("inputs.json"), "--runfiles", Root];
        Assert.Contains("Directory symlink requires explicit sync inputs", Sync(flags: flags, success: false));
    }

    [Fact]
    public void CompileGlobsRemainConfigurationSpecific()
    {
        MultiFrameworkGroup();
        Sync("""{"projects":{"App.csproj":{"frameworkOverrides":{"net11.0-windows":{"compileGlobs":["LongDirectoryPrefix/Sources/*.cs"]}}}}}""");
        var variants = Variants();
        Assert.False(variants["net11.0"].AsObject().ContainsKey("CompileGlobs"));
        Assert.Equal(new[] { Pattern }, Strings(variants["net11.0-windows"]["CompileGlobs"]));
        Assert.DoesNotContain(FirstSource, Strings(variants["net11.0-windows"]["Inputs"]));
    }

    private const string Targets = "Directory.Build.targets";
    private const string Library = "Library/Library.csproj";
    private const string LibraryXml = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""";
    private const string Destination = "bin/Release/net11.0/Library.dll";
    private const string Source = "Library/" + Destination;
    private const string LibraryReference = """{"Library/Library.csproj":"Library/obj/Release/net11.0/ref/Library.dll"}""";
    private static readonly string[] Qualify = ["--package-build", "--resolve-references"];
    private static object Mapping(object binding) => new { projects = new Dictionary<string, object> { [App] = binding } };
    private static string Digest(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static object Document(string xml, string[] targets, string[]? inputs = null, string[]? tasks = null) =>
        new { sha256 = Digest(System.Text.Encoding.UTF8.GetBytes(xml)), targets, inputs = inputs ?? [], tasks = tasks ?? [] };

    private object Reviewed(string path, string xml, string[] targets, string[]? inputs = null, string[]? tasks = null)
    {
        Write(path, xml);
        var documents = new Dictionary<string, object> { [path] = Document(xml, targets, inputs, tasks) };
        return new { projectDefaults = new { referenceBoundary = true, documents } };
    }

    private void AddLibrary(string remove = "", string xml = LibraryXml, bool code = true)
    {
        Write(Library, xml);
        if (code)
            Write("Library/Code.cs", "public class Library {}");
        var exclude = remove == "" ? "" : $"""<Compile Remove="{remove}" />""";
        Write(App, Project.Replace("</Project>", $"""<ItemGroup>{exclude}<ProjectReference Include="{Library}" /></ItemGroup></Project>"""));
    }

    private void UseLibrary(string xml = LibraryXml)
    {
        AddLibrary("Library/**/*.cs", xml);
        Write("Program.cs", "System.Console.WriteLine(new Library());");
    }

    private static void EqualJson(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Expected {expected}, got {actual}");

    [Fact]
    public void RemovedBackendMappingsFail()
    {
        foreach (var field in new[] { "packages", "tests" })
            Assert.Contains("do not support", Sync(new Dictionary<string, object> { [field] = new { } }, success: false));
        foreach (var (field, value) in new Dictionary<string, object>
        {
            ["tools"] = Array.Empty<string>(), ["linuxWorker"] = true, ["outputMode"] = "reference", ["referencePack"] = ":pack"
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

    [Fact]
    public void ResolvedCompilerInputsUsePrivateQualificationBuild()
    {
        UseLibrary();
        Assert.Contains("--package-build", Sync(flags: ["--resolve-references"], success: false));
        Sync(flags: Qualify);
        Assert.Equal(10, Graph()["Version"]!.GetValue<int>());
        var app = First();
        Assert.True(app["CompilerReferencesComplete"]!.GetValue<bool>());
        EqualJson(LibraryReference, app["CompilerReferences"]);
        Assert.Equal(Source, app["DependencyCopies"]![Destination]!.ToString());
        Assert.False(Path.Exists(PathOf("bin")));
        Assert.False(Path.Exists(PathOf("Library/obj")));
        Sync(flags: [.. Qualify, "--check"]);
        var before = File.ReadAllBytes(PathOf(Contract));
        Write("Library/Code.cs", "invalid C#");
        Assert.Contains("qualification Build failed", Sync(flags: Qualify, success: false));
        Assert.Equal(before, File.ReadAllBytes(PathOf(Contract)));
    }

    [Fact]
    public void RetiredCacheOptionsFailWithoutPublication()
    {
        Sync(flags: Qualify);
        var expected = Snapshot();
        string[][] cases =
        [
            ["--qualification-cache", "/unused"], ["--qualification-cache-url", "http://invalid"],
            ["--qualification-cache-read-only"], ["--seed-build-cache", "/unused"]
        ];
        foreach (var options in cases)
            Assert.Contains("Unknown or incomplete option", Sync(flags: [.. Qualify, .. options], success: false));
        Assert.Contains("do not support section", Sync("""{"restoreReuseInputs":["Program.cs"]}""", Qualify, false));
        Assert.Contains("explicit contract", Sync("""{"projectDefaults":{"replayOmissions":["discard.txt"]}}""", Qualify, false));
        Assert.Equal(expected, Snapshot());
        Delete("mappings.json");
        Sync(flags: [.. Qualify, "--check"]);
    }

    [Fact]
    public void FreshQualificationKeepsCustomRestoreInputs()
    {
        var mapping = Reviewed(Targets, """
            <Project>
            <Target Name="RestoreProbe" BeforeTargets="Restore">
            <Message Importance="High" Text="RESTORE_HOOK_RAN" />
            <Error Condition="'$([System.IO.File]::ReadAllText(`restore-input.txt`))' == 'fail'" Text="RESTORE_INPUT_CHANGED" />
            <MakeDir Directories="obj/empty-restore-product" />
            </Target>
            <Target Name="CheckRestoreProduct" BeforeTargets="Build">
            <Error Condition="!Exists(&apos;obj/empty-restore-product&apos;)" Text="Lost empty Restore product" />
            </Target>
            </Project>
            """, ["RestoreProbe", "CheckRestoreProduct"], ["restore-input.txt"]);
        Write("restore-input.txt", "pass");
        Assert.Contains("RESTORE_HOOK_RAN", Sync(mapping, Qualify));
        Assert.Contains("RESTORE_HOOK_RAN", Sync(mapping, Qualify));
        Write("restore-input.txt", "fail");
        var before = File.ReadAllBytes(PathOf(Contract));
        Assert.Contains("RESTORE_INPUT_CHANGED", Sync(mapping, Qualify, false));
        Assert.Equal(before, File.ReadAllBytes(PathOf(Contract)));
    }

    private sealed class Scratch : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("qualification-");
        public string FilePath(string relative) => Path.Combine(directory.FullName, relative);
        public void Dispose() => directory.Delete(true);
    }

    [Fact]
    public void FreshQualificationKeepsPackageSdkResolution()
    {
        Write("global.json", """{"sdk":{"version":"11.0.100"},"msbuild-sdks":{"Microsoft.DotNet.Arcade.Sdk":"1.0.0"}}""");
        Write(App, Project.Replace("<PropertyGroup>", """<Import Project="Sdk.props" Sdk="Microsoft.DotNet.Arcade.Sdk" /><PropertyGroup>"""));
        Write("Program.cs", "#if !DECLARED_PACKAGE_SDK\n#error Missing package SDK\n#endif\nSystem.Console.WriteLine(1);");
        using var scratch = new Scratch();
        string package = scratch.FilePath("runfiles/arcade");
        Directory.CreateDirectory(package);
        string archive = Path.Combine(package, "microsoft.dotnet.arcade.sdk.1.0.0.nupkg");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            void Add(string name, string body)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(body);
            }
            Add("Microsoft.DotNet.Arcade.Sdk.nuspec", "<package><metadata><id>Microsoft.DotNet.Arcade.Sdk</id><version>1.0.0</version><authors>fixture</authors><description>fixture</description></metadata></package>");
            Add("sdk/Sdk.props", "<Project><PropertyGroup><DefineConstants>$(DefineConstants);DECLARED_PACKAGE_SDK</DefineConstants></PropertyGroup></Project>");
            Add("sdk/Sdk.targets", "<Project />");
        }
        ZipFile.ExtractToDirectory(archive, package);
        string manifest = scratch.FilePath("inputs.json");
        File.WriteAllText(manifest, """{"inputs":[],"packages":[{"id":"Microsoft.DotNet.Arcade.Sdk","version":"1.0.0","runfile":"arcade"}],"packageLock":"@sdk//:packages"}""");
        string[] flags = [.. Qualify, "--inputs", manifest, "--runfiles", scratch.FilePath("runfiles")];
        Sync(flags: flags);
        var expected = Snapshot();
        Sync(flags: [.. flags, "--check"]);
        Assert.Equal(expected, Snapshot());
    }

    [Fact]
    public void QualificationRejectsOutputDirectorySymlinks()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "POSIX symbolic link fixture");
        const string targets = """<Project><Target Name="LinkOutput" AfterTargets="Build"><Exec Command="ln -s /tmp &quot;$(OutputPath)escape&quot;" /></Target></Project>""";
        Assert.Contains("Qualification output symlink", Sync(Reviewed(Targets, targets, ["LinkOutput"]), Qualify, false));
        Assert.False(Path.Exists(PathOf(Contract)));
    }

    [Fact]
    public void CustomTaskAssemblyIsReleasedBeforePrivateWorkspaceCleanup()
    {
        using var scratch = new Scratch();
        var engine = Path.Combine(SDK, "sdk/11.0.100");
        var references = new[] { "Microsoft.Build.Framework", "Microsoft.Build.Utilities.Core" }
            .Select(name => $"""<Reference Include="{name}" HintPath="{Path.Combine(engine, name + ".dll")}" Private="false" />""");
        File.WriteAllText(scratch.FilePath("Task.csproj"), LibraryXml.Replace("</Project>", $"<ItemGroup>{string.Concat(references)}</ItemGroup></Project>"));
        File.WriteAllText(scratch.FilePath("Task.cs"), """
            public sealed class FixtureTask : Microsoft.Build.Utilities.Task {
                public override bool Execute() {
                    Log.LogMessage(Microsoft.Build.Framework.MessageImportance.High, "PRIVATE_TASK_DLL=" + typeof(FixtureTask).Assembly.Location);
                    return true;
                }
            }
            """);
        var built = Run(Dotnet, ["build", scratch.FilePath("Task.csproj"), "-c", "Release", "-p:UseSharedCompilation=false", "-nodeReuse:false"],
            env: new Dictionary<string, string?> { ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false", ["MSBUILDUSESERVER"] = "0", ["MSBUILDDISABLENODEREUSE"] = "1" });
        Assert.True(built.Code == 0, built.Stdout + built.Stderr);
        Directory.CreateDirectory(PathOf("tasks"));
        string original = PathOf("tasks/Task.dll");
        File.Copy(scratch.FilePath("bin/Release/net11.0/Task.dll"), original);
        var digest = Digest(File.ReadAllBytes(original));
        var project = Project.Replace("</Project>", """<UsingTask TaskName="FixtureTask" AssemblyFile="tasks/Task.dll" /><Target Name="LoadFixtureTask" AfterTargets="Build"><FixtureTask /></Target></Project>""");
        var output = Sync(Reviewed(App, project, ["LoadFixtureTask"], ["tasks/Task.dll"], ["FixtureTask"]), Qualify);
        const string marker = "PRIVATE_TASK_DLL=";
        Assert.Contains(marker, output);
        var loaded = output.Split('\n').Select(x => x.Trim()).First(x => x.StartsWith(marker, StringComparison.Ordinal))[marker.Length..];
        Assert.NotEqual(Path.GetFullPath(original), Path.GetFullPath(loaded));
        Assert.False(Path.Exists(Directory.GetParent(loaded)!.Parent!.FullName), output);
        Assert.Equal(digest, Digest(File.ReadAllBytes(original)));
        Assert.True(First()["CompilerReferencesComplete"]!.GetValue<bool>());
    }

    private JsonNode Declaration(string field)
    {
        var line = Read(Bzl).Split('\n').First(x => x.Contains(field + " = ", StringComparison.Ordinal));
        return JsonNode.Parse(line.Split(" = ")[1].Trim().TrimEnd(','))!;
    }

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

    [Fact]
    public void SandboxDefaultRequiresSeparateStandardProjectDirectories()
    {
        Write("Lib/Lib.csproj", LibraryXml);
        const string app = "App/App.csproj";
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

    private void TwoReferences(string first, string second, string exclude = "")
    {
        string Reference(string name, string properties)
        {
            Write($"{name}/{name}.csproj", LibraryXml.Replace(Framework, properties));
            Write($"{name}/Code.cs", $"/// <summary>Public dependency.</summary>\npublic class {name} {{}}");
            return $"""<ProjectReference Include="{name}/{name}.csproj" />""";
        }
        Write(App, Project.Replace("</Project>", $"<ItemGroup>{exclude}{Reference("First", first)}{Reference("Second", second)}</ItemGroup></Project>"));
    }

    [Fact]
    public void SerialAndParallelQualificationPreserveSelectedArtifacts()
    {
        TwoReferences(Frameworks + "<ProduceReferenceAssembly>false</ProduceReferenceAssembly>",
            Frameworks + "<GenerateDocumentationFile>true</GenerateDocumentationFile>", """<Compile Remove="First/**;Second/**" />""");
        void Build(string cpus) => Sync(flags: Qualify, env: new Dictionary<string, string?> { ["DOTNET_PROCESSOR_COUNT"] = cpus });
        Build("1");
        var expected = Snapshot();
        Build("4");
        Assert.Equal(expected, Snapshot());
        var selected = First();
        EqualJson("""{"First/First.csproj":"First/bin/Release/net11.0/First.dll","Second/Second.csproj":"Second/obj/Release/net11.0/ref/Second.dll"}""",
            selected["CompilerReferences"]);
        Assert.Equal("Second/bin/Release/net11.0/Second.xml", selected["DependencyCopies"]!["bin/Release/net11.0/Second.xml"]!.ToString());
        Assert.False(Path.Exists(PathOf("bin")));
        Assert.False(Path.Exists(PathOf("First/obj")));
        Sync(flags: [.. Qualify, "--check"]);
    }

    private const string Peer = "Peer/Peer.csproj";

    private string PrepareRoots(JsonNode contract, bool success = true)
    {
        using var scratch = new Scratch();
        var payload = scratch.FilePath(Contract);
        var workspace = scratch.FilePath("workspace");
        var prepared = scratch.FilePath("prepared");
        File.WriteAllText(payload, contract.ToJsonString());
        foreach (var input in Strings(contract["Restore"]!["Inputs"]))
        {
            var target = Path.Combine(workspace, input);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(PathOf(input), target);
        }
        var result = Run(Dotnet, [GraphRunner, "prepare", workspace, payload, scratch.FilePath("report.json"), prepared]);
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

    [Fact]
    public void ResolvedCompilerInputsRejectConflictingManualSelection()
    {
        UseLibrary();
        var mapping = Mapping(new { referenceBoundary = true, compilerReferences = new Dictionary<string, string> { [Library] = Source } });
        Assert.Contains("differ from SDK selection", Sync(mapping, Qualify, false));
    }

    [Fact]
    public void ResolvedCompilerInputsSelectMultiTargetConfiguration()
    {
        UseLibrary(LibraryXml.Replace(Framework, "<TargetFrameworks>net11.0-windows;net11.0</TargetFrameworks>"));
        Sync(flags: Qualify);
        EqualJson(LibraryReference, First()["CompilerReferences"]);
        Assert.Equal(3, Configurations(Library).Count);
    }

    [Fact]
    public void QualificationRejectsInputMutationWithoutTouchingSources()
    {
        var project = Project.Replace("</Project>", """<Target Name="Mutate" BeforeTargets="CoreCompile"><WriteLinesToFile File="Program.cs" Lines="System.Console.WriteLine(2)%3B" Overwrite="true" /></Target></Project>""");
        var mapping = Reviewed(App, project, ["Mutate"]);
        var original = File.ReadAllBytes(PathOf("Program.cs"));
        Assert.Contains("modified a declared input", Sync(mapping, Qualify, false));
        if (!OperatingSystem.IsWindows())
        {
            using var scratch = new Scratch();
            string output = scratch.FilePath("prepared");
            string paths = scratch.FilePath("paths.params");
            string manifest = scratch.FilePath("inputs.json");
            File.WriteAllText(paths, "App.csproj\nProgram.cs\n");
            File.WriteAllText(manifest, """{"inputs":[],"packages":[],"packageLock":null}""");
            var result = Run(Dotnet, [Runner, "prepare", paths, output, "-", manifest, "mappings.json", Path.Combine(SDK, "sdk/11.0.100"),
                App, "--configuration", "Release", .. Qualify], Root);
            Assert.NotEqual(0, result.Code);
            Assert.Contains("modified a declared input", result.Stderr);
            Assert.Empty(Directory.EnumerateFileSystemEntries(output));
        }
        Assert.Equal(original, File.ReadAllBytes(PathOf("Program.cs")));
        Assert.False(Path.Exists(PathOf(Contract)));
    }

    [Fact]
    public void QualificationRejectsOutputsOutsidePrivateWorkspace()
    {
        using var outside = new Scratch();
        Write(App, Project.Replace("</PropertyGroup>", $"<OutputPath>{outside.FilePath("products")}/</OutputPath></PropertyGroup>"));
        Sync(flags: Qualify, success: false);
        Assert.False(Path.Exists(outside.FilePath("products")));
        Assert.False(Path.Exists(PathOf(Contract)));
    }

    [Fact]
    public void CompilerFileMustBeDeclaredForItsConsumer()
    {
        using var scratch = new Scratch();
        var empty = scratch.FilePath("empty");
        Directory.CreateDirectory(empty);
        File.WriteAllText(scratch.FilePath("Hidden.csproj"), LibraryXml);
        File.WriteAllText(scratch.FilePath("Code.cs"), "public class Hidden {}");
        var built = Run(Dotnet, ["build", scratch.FilePath("Hidden.csproj"), "-c", "Release", "-p:UseSharedCompilation=false",
            "-p:NuGetAudit=false", "-p:RestoreSources=" + empty]);
        Assert.True(built.Code == 0, built.Stdout + built.Stderr);
        AddLibrary();
        File.Copy(scratch.FilePath("bin/Release/net11.0/Hidden.dll"), PathOf("Library/Hidden.dll"));
        var project = Project.Replace("</Project>", """
            <ItemGroup><Compile Remove="Library/**/*.cs" /><None Remove="Library/**" /><ProjectReference Include="Library/Library.csproj" /></ItemGroup>
            <Target Name="InjectHidden" BeforeTargets="FindReferenceAssembliesForReferences">
              <ItemGroup><ReferencePath Include="Library/Hidden.dll"><Aliases>hidden</Aliases></ReferencePath></ItemGroup>
            </Target></Project>
            """);
        Write(App, project);
        var documents = new Dictionary<string, object> { [App] = Document(project, ["InjectHidden"]) };
        var mapping = new
        {
            projectDefaults = new { referenceBoundary = true },
            projects = new Dictionary<string, object> { [App] = new { documents } }
        };
        Assert.Contains("Undeclared resolved compiler input", Sync(mapping, Qualify, false));
        documents[App] = Document(project, ["InjectHidden"], ["Library/Hidden.dll"]);
        Sync(mapping, Qualify);
    }

    [Fact]
    public void AmbiguousDependencyCopiesRequireExplicitSelection()
    {
        const string properties = Framework + "<AssemblyName>Shared</AssemblyName>";
        TwoReferences(properties, properties);
        Assert.Contains("Ambiguous graph dependency copy", Sync(Mapping(new { referenceBoundary = true }), success: false));
        string[] extensions = ["dll", "pdb", "xml"];
        var dependencyCopies = new Dictionary<string, string>();
        foreach (var destination in new[] { "", "publish/" })
            foreach (var extension in extensions)
                dependencyCopies[$"bin/$(Configuration)/net11.0/{destination}Shared.{extension}"] = $"First/bin/$(Configuration)/net11.0/Shared.{extension}";
        Sync(Mapping(new { referenceBoundary = true, dependencyCopies }));
        var actual = First()["DependencyCopies"]!.AsObject().Select(pair => pair.Value!.ToString()).ToHashSet();
        Assert.Equal(extensions.Select(x => "First/bin/Release/net11.0/Shared." + x).ToHashSet(), actual);
        EqualJson("""{"bin/Release/net11.0":["First/bin/Release/net11.0/Shared.dll","First/bin/Release/net11.0/Shared.pdb"]}""", Declaration("runtime_copies"));
    }
}
