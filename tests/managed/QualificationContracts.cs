using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;

public sealed class QualificationContracts : ContractFixture
{
    [Theory]
    [InlineData(null)]
    [InlineData("reject\n")]
    public void ContractPreviewRequiresApprovalBeforeBuild(string? reply)
    {
        using var scratch = new TemporaryFolder();
        var request = scratch.At("request.json");
        var mappings = scratch.At("mappings.json");
        var result = scratch.At("result.json");
        Write("Program.cs", "#error Must not compile a rejected evaluation");
        Write(mappings, "{}");
        Json(request, new
        {
            Workspace = Root,
            Entries = new[] { App },
            Mappings = mappings,
            Inputs = new { Inputs = Array.Empty<object>(), Packages = Array.Empty<object>(), PackageLock = ":packages" },
        });
        var start = new ProcessStartInfo(Dotnet, [Runner, "evaluate-contract", SelectedSdk, request, result, "--qualify"])
        {
            RedirectStandardInput = true,
        };
        start.Environment["DOTNET_ROOT"] = SDK;
        var (code, stdout, stderr) = ProcessCapture.Run(start, TimeSpan.FromMinutes(2), reply);
        Assert.NotEqual(0, code);
        Assert.Contains("contract-ready", stdout);
        Assert.Contains("Contract qualification was not approved", stderr);
        Assert.True(File.Exists(result + ".preview"));
        Assert.False(File.Exists(result));
        Assert.False(File.Exists(PathOf(Bzl)));
        Assert.False(Directory.Exists(PathOf("obj")));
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
        var before = Bytes(Contract);
        Write("Library/Code.cs", "invalid C#");
        Assert.Contains("qualification Build failed", Sync(flags: Qualify, success: false));
        Assert.Equal(before, Bytes(Contract));
    }

    [Fact]
    public void IsolatedLockedReferenceInferenceMatchesQualificationBuild()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Prepared reference inference uses a POSIX action");
        const string package = "fixture.dependency.1.0.0.nupkg";
        const string compileAsset = "/fixture.dependency/1.0.0/ref/net11.0/Dependency.dll";
        const string runtimeAsset = ".nuget/fixture.dependency/1.0.0/lib/net11.0/Dependency.dll";
        const string outputDirectory = "bin/Release/net11.0";
        const string runtimeOutput = outputDirectory + "/Dependency.dll";
        const string props = "Directory.Build.props";
        const string reviewedProps = "<Project><PropertyGroup><UseAppHost>false</UseAppHost><LangVersion>latest</LangVersion></PropertyGroup></Project>";
        using var scratch = new TemporaryFolder();
        var feed = Directory.CreateDirectory(scratch.At("feed")).FullName;
        var dependency = Directory.CreateDirectory(scratch.At("dependency")).FullName;
        var archivePath = Path.Combine(feed, package);
        var dependencyProject = Path.Combine(dependency, "Dependency.csproj");
        File.WriteAllText(dependencyProject, LibraryXml);
        File.WriteAllText(Path.Combine(dependency, "Code.cs"), "public static class FixtureDependency { public static int Value => 42; }");
        BuildDotnetProject(dependencyProject, ["-p:NuGetAudit=false"], cwd: Root);
        var implementation = Path.Combine(dependency, outputDirectory, "Dependency.dll");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("Fixture.Dependency.nuspec").Open()))
                writer.Write("<package><metadata><id>Fixture.Dependency</id><version>1.0.0</version><authors>fixture</authors><description>fixture</description></metadata></package>");
            archive.CreateEntryFromFile(implementation, "lib/net11.0/Dependency.dll");
            archive.CreateEntryFromFile(Path.Combine(dependency, "obj/Release/net11.0/ref/Dependency.dll"), "ref/net11.0/Dependency.dll");
        }

        Write(App, Project.Replace("</Project>", """<ItemGroup><PackageReference Include="Fixture.Dependency" Version="1.0.0" /></ItemGroup></Project>"""));
        Write("Program.cs", "System.Console.WriteLine(FixtureDependency.Value);");
        Write(props, reviewedProps);
        Write("NuGet.Config", "<configuration><packageSources><clear/></packageSources></configuration>");
        RunSdk("restore", App, "--source", feed, "--packages", scratch.At("control-packages"), "-p:NuGetAudit=false", "-p:RestorePackagesWithLockFile=true");

        // Compare the exact SDK compiler item list and the actual copied bytes.
        string[] CompilerFiles(string targets) => JsonNode.Parse(RunSdk("msbuild", App, "-nologo", "-v:q",
            "-p:Configuration=Release", "-p:UseSharedCompilation=false", "-t:" + targets, "-getItem:ReferencePathWithRefAssemblies"))!
            ["Items"]!["ReferencePathWithRefAssemblies"]!.AsArray().Select(item => item!["FullPath"]!.ToString().Replace('\\', '/')).ToArray();
        var compiler = CompilerFiles("FindReferenceAssembliesForReferences;_CopyFilesMarkedCopyLocal");
        Assert.Contains(compiler, path => path.EndsWith(compileAsset, StringComparison.Ordinal));
        Assert.False(File.Exists(PathOf(outputDirectory, "App.dll")));
        Assert.Equal(File.ReadAllBytes(implementation), Bytes(runtimeOutput));
        Assert.Equal(compiler, CompilerFiles("Build"));
        Directory.Delete(PathOf("bin"), recursive: true);
        Directory.Delete(PathOf("obj"), recursive: true);

        var stage = scratch.At("stage.json");
        var mappings = scratch.At("mappings.json");
        var bindings = $$"""{"inputs":[],"packages":[{"id":"Fixture.Dependency","version":"1.0.0","runfile":"{{package}}","archive":true}],"packageLock":"//:locked"}""";
        Json(stage, new[] { new { path = package, file = archivePath } });
        Write(mappings, """{"projectDefaults":{"referenceBoundary":true}}""");

        string PrepareDependency(string name, bool infer, string? error = null)
        {
            var output = scratch.At(name);
            var result = Prepare([App, "Program.cs", props, "NuGet.Config", "packages.lock.json"], output, mappings, stage,
                bindings, release: false, flags: infer ? [.. Qualify, "--infer-references"] : Qualify);
            if (error == null) result.Check();
            else result.Reject(error);
            return output;
        }
        var full = PrepareDependency("qualified", infer: false);
        // Inference consumes source membership only. Prove it needs no compilable body.
        var program = Read("Program.cs");
        Write("Program.cs", "#error Inference must not compile");
        var inferred = PrepareDependency("inferred", infer: true);
        Write("Program.cs", program);
        foreach (var file in new[] { Contract, Bzl })
            Assert.Equal(File.ReadAllBytes(Path.Combine(full, file)), File.ReadAllBytes(Path.Combine(inferred, file)));
        var selection = Configuration(ReadJson(Path.Combine(inferred, Contract)));
        Assert.True(selection["CompilerReferencesComplete"]!.GetValue<bool>());
        Assert.Equal(runtimeAsset, selection["DependencyCopies"]![runtimeOutput]!.ToString());
        Assert.False(Directory.Exists(PathOf("bin")));

        var localFeed = Directory.CreateDirectory(PathOf(".package-source")).FullName;
        File.Copy(archivePath, Path.Combine(localFeed, package));
        string[] BuildOutputs(string prepared, string report)
        {
            GraphAction(Path.Combine(prepared, Contract), scratch.At(report), cwd: Root).Check();
            Assert.Equal("42", Command(PathOf(outputDirectory, "App.dll")));
            Assert.Equal(File.ReadAllBytes(implementation), Bytes(runtimeOutput));
            var outputs = Directory.GetFiles(PathOf(outputDirectory)).Order(StringComparer.Ordinal)
                .Select(path => Path.GetFileName(path) + " " + Digest(path)).ToArray();
            Directory.Delete(PathOf("bin"), recursive: true);
            Directory.Delete(PathOf("obj"), recursive: true);
            Directory.Delete(PathOf(".nuget"), recursive: true);
            return outputs;
        }
        Assert.Equal(BuildOutputs(full, "qualified-report.json"), BuildOutputs(inferred, "inferred-report.json"));

        Write(props, reviewedProps.Replace("latest", "$([System.String]::Copy('latest'))"));
        PrepareDependency("qualified-with-property-function", infer: false);
        var rejected = PrepareDependency("rejected", infer: true, error: "Reference inference requires reviewed SDK projects");
        Assert.Empty(Directory.GetFileSystemEntries(rejected));

        string RunSdk(params string[] args)
        {
            var result = DotnetRun(args, Root);
            result.Check();
            return result.Stdout;
        }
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
        var before = Bytes(Contract);
        Assert.Contains("RESTORE_INPUT_CHANGED", Sync(mapping, Qualify, false));
        Assert.Equal(before, Bytes(Contract));
    }

    [Fact]
    public void FreshQualificationKeepsPackageSdkResolution()
    {
        Write("global.json", """{"sdk":{"version":"11.0.101"},"msbuild-sdks":{"Microsoft.DotNet.Arcade.Sdk":"1.0.0"}}""");
        Write(App, Project.Replace("<PropertyGroup>", """<Import Project="Sdk.props" Sdk="Microsoft.DotNet.Arcade.Sdk" /><PropertyGroup>"""));
        Write("Program.cs", "#if !DECLARED_PACKAGE_SDK\n#error Missing package SDK\n#endif\nSystem.Console.WriteLine(1);");
        using var scratch = new TemporaryFolder();
        string package = scratch.At("runfiles/arcade");
        Directory.CreateDirectory(package);
        string archive = Path.Combine(package, "microsoft.dotnet.arcade.sdk.1.0.0.nupkg");
        WritePackage(archive,
            ("Microsoft.DotNet.Arcade.Sdk.nuspec", "<package><metadata><id>Microsoft.DotNet.Arcade.Sdk</id><version>1.0.0</version><authors>fixture</authors><description>fixture</description></metadata></package>"),
            ("sdk/Sdk.props", "<Project><PropertyGroup><DefineConstants>$(DefineConstants);DECLARED_PACKAGE_SDK</DefineConstants></PropertyGroup></Project>"),
            ("sdk/Sdk.targets", "<Project />"));
        ZipFile.ExtractToDirectory(archive, package);
        string manifest = scratch.At("inputs.json");
        File.WriteAllText(manifest, """{"inputs":[],"packages":[{"id":"Microsoft.DotNet.Arcade.Sdk","version":"1.0.0","runfile":"arcade"}],"packageLock":"@sdk//:packages"}""");
        string[] flags = [.. Qualify, "--inputs", manifest, "--runfiles", scratch.At("runfiles")];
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
        using var scratch = new TemporaryFolder();
        var engine = SelectedSdk;
        var references = new[] { "Microsoft.Build.Framework", "Microsoft.Build.Utilities.Core" }
            .Select(name => $"""<Reference Include="{name}" HintPath="{Path.Combine(engine, name + ".dll")}" Private="false" />""");
        File.WriteAllText(scratch.At("Task.csproj"), LibraryXml.Replace("</Project>", $"<ItemGroup>{string.Concat(references)}</ItemGroup></Project>"));
        File.WriteAllText(scratch.At("Task.cs"), """
            public sealed class FixtureTask : Microsoft.Build.Utilities.Task {
                public override bool Execute() {
                    Log.LogMessage(Microsoft.Build.Framework.MessageImportance.High, "PRIVATE_TASK_DLL=" + typeof(FixtureTask).Assembly.Location);
                    return true;
                }
            }
            """);
        BuildDotnetProject(scratch.At("Task.csproj"), ["-nodeReuse:false"],
            env: new Dictionary<string, string?> { ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false", ["MSBUILDUSESERVER"] = "0", ["MSBUILDDISABLENODEREUSE"] = "1" });
        Directory.CreateDirectory(PathOf("tasks"));
        string original = PathOf("tasks/Task.dll");
        File.Copy(scratch.At("bin/Release/net11.0/Task.dll"), original);
        var digest = Digest(original);
        var project = Project.Replace("</Project>", """<UsingTask TaskName="FixtureTask" AssemblyFile="tasks/Task.dll" /><Target Name="LoadFixtureTask" AfterTargets="Build"><FixtureTask /></Target></Project>""");
        var output = Sync(Reviewed(App, project, ["LoadFixtureTask"], ["tasks/Task.dll"], ["FixtureTask"]), Qualify);
        const string marker = "PRIVATE_TASK_DLL=";
        Assert.Contains(marker, output);
        var loaded = output.Split('\n').Select(x => x.Trim()).First(x => x.StartsWith(marker, StringComparison.Ordinal))[marker.Length..];
        Assert.NotEqual(Path.GetFullPath(original), Path.GetFullPath(loaded));
        Assert.False(Path.Exists(Directory.GetParent(loaded)!.Parent!.FullName), output);
        Assert.Equal(digest, Digest(original));
        Assert.True(First()["CompilerReferencesComplete"]!.GetValue<bool>());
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
        var original = Bytes("Program.cs");
        Assert.Contains("modified a declared input", Sync(mapping, Qualify, false));
        if (!OperatingSystem.IsWindows())
        {
            using var scratch = new TemporaryFolder();
            string output = scratch.At("prepared");
            Prepare([App, "Program.cs"], output, "mappings.json", flags: Qualify).Reject("modified a declared input");
            Assert.Empty(Directory.EnumerateFileSystemEntries(output));
        }
        Assert.Equal(original, Bytes("Program.cs"));
        Assert.False(Path.Exists(PathOf(Contract)));
    }

    [Fact]
    public void QualificationRejectsOutputsOutsidePrivateWorkspace()
    {
        using var outside = new TemporaryFolder();
        Write(App, Project.Replace("</PropertyGroup>", $"<OutputPath>{outside.At("products")}/</OutputPath></PropertyGroup>"));
        Sync(flags: Qualify, success: false);
        Assert.False(Path.Exists(outside.At("products")));
        Assert.False(Path.Exists(PathOf(Contract)));
    }

    [Fact]
    public void CompilerFileMustBeDeclaredForItsConsumer()
    {
        using var scratch = new TemporaryFolder();
        var empty = scratch.At("empty");
        Directory.CreateDirectory(empty);
        File.WriteAllText(scratch.At("Hidden.csproj"), LibraryXml);
        File.WriteAllText(scratch.At("Code.cs"), "public class Hidden {}");
        BuildDotnetProject(scratch.At("Hidden.csproj"), ["-p:NuGetAudit=false", "-p:RestoreSources=" + empty]);
        AddLibrary();
        File.Copy(scratch.At("bin/Release/net11.0/Hidden.dll"), PathOf("Library/Hidden.dll"));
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
