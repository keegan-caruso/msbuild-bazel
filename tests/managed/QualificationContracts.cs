using System.IO.Compression;
using System.Text.Json.Nodes;

public sealed class QualificationContracts : ContractFixture
{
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
        RunSdk("build", dependencyProject, "-c", "Release", "-p:NuGetAudit=false", "-p:UseSharedCompilation=false");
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
        Assert.Equal(File.ReadAllBytes(implementation), File.ReadAllBytes(PathOf(runtimeOutput)));
        Assert.Equal(compiler, CompilerFiles("Build"));
        Directory.Delete(PathOf("bin"), recursive: true);
        Directory.Delete(PathOf("obj"), recursive: true);

        var paths = scratch.At("paths.params");
        var manifest = scratch.At("inputs.json");
        var stage = scratch.At("stage.json");
        var mappings = scratch.At("mappings.json");
        File.WriteAllLines(paths, [App, "Program.cs", props, "NuGet.Config", "packages.lock.json"]);
        File.WriteAllText(manifest, $$"""{"inputs":[],"packages":[{"id":"Fixture.Dependency","version":"1.0.0","runfile":"{{package}}","archive":true}],"packageLock":"//:locked"}""");
        File.WriteAllText(stage, System.Text.Json.JsonSerializer.Serialize(new[] { new { path = package, file = archivePath } }));
        File.WriteAllText(mappings, """{"projectDefaults":{"referenceBoundary":true}}""");

        string Prepare(string name, bool infer, int compilations)
        {
            var output = scratch.At(name);
            var result = Run(Dotnet, [Runner, "prepare", paths, output, stage, manifest, mappings, SelectedSdk, App, .. Qualify,
                .. infer ? new[] { "--infer-references" } : []], Root,
                new Dictionary<string, string?> { ["RULES_MSBUILD_SYNC_PROFILE"] = "1" });
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            Assert.Contains($"\"compilations\":{compilations},", result.Stderr);
            return output;
        }
        var full = Prepare("qualified", infer: false, compilations: 1);
        var inferred = Prepare("inferred", infer: true, compilations: 0);
        foreach (var file in new[] { Contract, Bzl })
            Assert.Equal(File.ReadAllBytes(Path.Combine(full, file)), File.ReadAllBytes(Path.Combine(inferred, file)));
        var contract = JsonNode.Parse(File.ReadAllText(Path.Combine(inferred, Contract)))!;
        var selection = contract["Projects"]![App]!["Configurations"]![0]!;
        Assert.True(selection["CompilerReferencesComplete"]!.GetValue<bool>());
        Assert.Equal(runtimeAsset, selection["DependencyCopies"]![runtimeOutput]!.ToString());
        Assert.False(Directory.Exists(PathOf("bin")));

        var localFeed = Directory.CreateDirectory(PathOf(".package-source")).FullName;
        File.Copy(archivePath, Path.Combine(localFeed, package));
        string[] BuildOutputs(string prepared, string report)
        {
            var build = Run(Dotnet, [GraphRunner, "action", Root, Path.Combine(prepared, Contract), scratch.At(report)], Root);
            Assert.True(build.Code == 0, build.Stdout + build.Stderr);
            Assert.Equal("42", Command(PathOf(outputDirectory, "App.dll")));
            Assert.Equal(File.ReadAllBytes(implementation), File.ReadAllBytes(PathOf(runtimeOutput)));
            var outputs = Directory.GetFiles(PathOf(outputDirectory)).Order(StringComparer.Ordinal)
                .Select(path => Path.GetFileName(path) + " " + Digest(File.ReadAllBytes(path))).ToArray();
            Directory.Delete(PathOf("bin"), recursive: true);
            Directory.Delete(PathOf("obj"), recursive: true);
            Directory.Delete(PathOf(".nuget"), recursive: true);
            return outputs;
        }
        Assert.Equal(BuildOutputs(full, "qualified-report.json"), BuildOutputs(inferred, "inferred-report.json"));

        Write(props, reviewedProps.Replace("latest", "$([System.String]::Copy('latest'))"));
        _ = Prepare("qualified-with-property-function", infer: false, compilations: 1);
        var rejected = Run(Dotnet, [Runner, "prepare", paths, scratch.At("rejected"), stage, manifest, mappings, SelectedSdk, App,
            .. Qualify, "--infer-references"], Root);
        Assert.NotEqual(0, rejected.Code);
        Assert.Contains("Reference inference requires reviewed SDK projects", rejected.Stderr);
        Assert.Empty(Directory.GetFileSystemEntries(scratch.At("rejected")));

        string RunSdk(params string[] args)
        {
            var result = Run(Dotnet, args, Root);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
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
        var before = File.ReadAllBytes(PathOf(Contract));
        Assert.Contains("RESTORE_INPUT_CHANGED", Sync(mapping, Qualify, false));
        Assert.Equal(before, File.ReadAllBytes(PathOf(Contract)));
    }

    [Fact]
    public void FreshQualificationKeepsPackageSdkResolution()
    {
        Write("global.json", """{"sdk":{"version":"11.0.100"},"msbuild-sdks":{"Microsoft.DotNet.Arcade.Sdk":"1.0.0"}}""");
        Write(App, Project.Replace("<PropertyGroup>", """<Import Project="Sdk.props" Sdk="Microsoft.DotNet.Arcade.Sdk" /><PropertyGroup>"""));
        Write("Program.cs", "#if !DECLARED_PACKAGE_SDK\n#error Missing package SDK\n#endif\nSystem.Console.WriteLine(1);");
        using var scratch = new TemporaryFolder();
        string package = scratch.At("runfiles/arcade");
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
        var built = Run(Dotnet, ["build", scratch.At("Task.csproj"), "-c", "Release", "-p:UseSharedCompilation=false", "-nodeReuse:false"],
            env: new Dictionary<string, string?> { ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false", ["MSBUILDUSESERVER"] = "0", ["MSBUILDDISABLENODEREUSE"] = "1" });
        Assert.True(built.Code == 0, built.Stdout + built.Stderr);
        Directory.CreateDirectory(PathOf("tasks"));
        string original = PathOf("tasks/Task.dll");
        File.Copy(scratch.At("bin/Release/net11.0/Task.dll"), original);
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
        var original = File.ReadAllBytes(PathOf("Program.cs"));
        Assert.Contains("modified a declared input", Sync(mapping, Qualify, false));
        if (!OperatingSystem.IsWindows())
        {
            using var scratch = new TemporaryFolder();
            string output = scratch.At("prepared");
            string paths = scratch.At("paths.params");
            string manifest = scratch.At("inputs.json");
            File.WriteAllText(paths, "App.csproj\nProgram.cs\n");
            File.WriteAllText(manifest, """{"inputs":[],"packages":[],"packageLock":null}""");
            var result = Run(Dotnet, [Runner, "prepare", paths, output, "-", manifest, "mappings.json", SelectedSdk,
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
        var built = Run(Dotnet, ["build", scratch.At("Hidden.csproj"), "-c", "Release", "-p:UseSharedCompilation=false",
            "-p:NuGetAudit=false", "-p:RestoreSources=" + empty]);
        Assert.True(built.Code == 0, built.Stdout + built.Stderr);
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
