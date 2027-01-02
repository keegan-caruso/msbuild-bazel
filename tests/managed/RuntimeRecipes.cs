using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Text.Json.Nodes;
using RulesMSBuild;
using RulesMSBuild.SourceTools;

public sealed class RuntimeRecipes : ToolFixture
{
    private const string Revision = "fixture";
    private const string Source = "runtime-" + Revision;

    private void WriteResources(int count)
    {
        for (var index = 0; index < count; index++)
            Write($"{Source}/src/managed/Resources/xlf/Strings.{index}.xlf", "<xliff/>");
    }

    private string Archive(string name)
    {
        var archive = PathOf(name + ".tar.gz");
        using var gzip = new GZipStream(File.Create(archive), CompressionLevel.Fastest);
        TarFile.CreateFromDirectory(PathOf(Source), gzip, includeBaseDirectory: true);
        return archive;
    }

    private Dictionary<string, string> Trees(string root) =>
        new[] { "restore/src", "restore/eng", "build/src", "build/eng" }.ToDictionary(stage => stage, stage => PathOf(root, stage));

    [Theory]
    [InlineData("ref", 176)]
    [InlineData("aspnet", 132)]
    public void DeveloperPackManifestsIgnoreSelectionOrder(string kind, int count)
    {
        using var driver = new TemporaryFolder();
        var packs = RawGraphFixture.Assemble(driver, "msbuild/source_runtime/packs/Program.cs", "msbuild/source_runtime/packs/Packs.csproj");
        void WriteAssembly(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var assembly = new PersistedAssemblyBuilder(new AssemblyName(name) { Version = new Version(11, 0, 1, 0) }, typeof(object).Assembly);
            assembly.DefineDynamicModule(name);
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf(path))!);
            assembly.Save(PathOf(path));
        }

        // Exercise the real membership and identity checks with empty managed assemblies.
        const string bin = "artifacts/bin/";
        var names = Enumerable.Range(0, count).Select(i => $"Assembly{i}").ToArray();
        if (kind == "ref")
        {
            for (int i = 0; i < 6; i++) WriteAssembly(bin + $"microsoft.netcore.app.ref/analyzers/dotnet/cs/Analyzer{i}.dll");
            WriteAssembly(bin + "Microsoft.Extensions.Logging.Generators.Roslyn4.4/Release/netstandard2.0/Microsoft.Extensions.Logging.Generators.dll");
            WriteAssembly(bin + "Microsoft.Extensions.Options.SourceGeneration/Release/netstandard2.0/Microsoft.Extensions.Options.SourceGeneration.dll");
            Write("manifest", "Sample|${ProductVersion}");
        }
        else Json("manifest", new { members = names.ToDictionary(name => name, _ => new { token = "" }) });
        foreach (string name in names)
            WriteAssembly(kind == "ref" ? bin + $"{name}/ref/Release/net11.0/{name}.dll" : $"framework/{name}/obj/Release/net11.0/ref/{name}.dll");
        foreach (string order in new[] { "forward", "reverse" })
        {
            Json("selection.json", names.ToDictionary(name => name + ".csproj", name => new[] { "", name + ".dll" }));
            Command(packs, kind, PathOf(order), Root, PathOf("selection.json"), PathOf("manifest"));
            Array.Reverse(names);
        }
        foreach (string file in new[] { "FrameworkList.xml", "PlatformManifest.txt", "PackageOverrides.txt" })
            Assert.Equal(Bytes("forward", "11.0.1/data", file), Bytes("reverse", "11.0.1/data", file));
    }

    [Fact]
    public void RuntimePackUsesSelectedArchitecture()
    {
        using var driver = new TemporaryFolder();
        var packs = RawGraphFixture.Assemble(driver, "msbuild/source_runtime/packs/Program.cs", "msbuild/source_runtime/packs/Packs.csproj");
        const string shared = "shared/Microsoft.NETCore.App/11.0.1";
        Directory.CreateDirectory(PathOf(shared));
        for (int i = 0; i < 181; i++) File.Copy(packs, PathOf(shared, $"Managed{i}.dll"));
        for (int i = 0; i < 14; i++) Write($"{shared}/Native{i}.so", "native");
        Write("host/fxr/11.0.1/libhostfxr.so", "host");
        foreach (string rid in new[] { "linux-arm64", "linux-x64" })
        {
            Command(packs, "runtime", PathOf(rid), Root, rid);
            var manifest = Read($"{rid}/11.0.1/data/RuntimeList.xml");
            Assert.Contains($"runtimes/{rid}/lib/net11.0/Managed0.dll", manifest);
            Assert.Contains($"runtimes/{rid}/native/libhostfxr.so", manifest);
            Assert.Equal("native", Read($"{rid}/11.0.1/runtimes/{rid}/native/Native0.so"));
        }
    }

    [Theory]
    [InlineData("10.0.16", "arm64", 172, 54)]
    [InlineData("10.0.16", "x64", 172, 54)]
    [InlineData("11.0.1", "arm64", 181, 63)]
    [InlineData("11.0.1", "x64", 181, 63)]
    public void ProductSelectionDrivesSync(string version, string architecture, int count, int multiTarget)
    {
        var root = Path.Combine(Repository, "msbuild/source_runtime");
        var platform = Path.Combine(root, version, "linux-arm64");
        var release = JsonNode.Parse(File.ReadAllText(Path.Combine(platform, "mappings.json")))!;
        release["architecture"] = architecture;
        Json("recipe.json", release);
        var recipe = PathOf("recipe.json");
        var outputs = Path.Combine(platform, "outputs.json");
        var common = Path.Combine(root, "mappings.json");
        var destination = PathOf("expanded.json");
        var projects = RuntimeMappings.Write(recipe, outputs, destination, common);
        var mapping = ReadJson("expanded.json");
        var entries = mapping["entryProperties"]!.AsObject();
        Assert.Equal(count, projects.Length);
        Assert.Equal(projects, entries.Select(entry => entry.Key));
        Assert.Equal(multiTarget, entries.Count(entry => entry.Value!["TargetFramework"] != null));
        Assert.True((bool)mapping["projectDefaults"]!["preparedRestore"]!);
        Assert.Equal("linux", (string?)mapping["projectDefaults"]!["properties"]!["TargetOS"]);
        Assert.Equal(architecture, (string?)mapping["projectDefaults"]!["properties"]!["TargetArchitecture"]);
        var text = Read("expanded.json");
        Assert.Contains($"artifacts/bin/coreclr/linux.{architecture}.Release/PDB/System.Private.CoreLib.pdb", text);
        Assert.Contains($"microsoft.netcore.app.runtime.linux-{architecture}/Release/runtimes/linux-{architecture}/", text);
        Assert.Contains($"linux-Release-{architecture}/shared/Microsoft.NETCore.App/{version}/", text);
        Assert.Equal("true", (string?)mapping["projectDefaults"]!["properties"]!["DeterministicSourcePaths"]);
        Assert.Null(mapping["linux"]);
        var producers = JsonNode.Parse(File.ReadAllText(outputs))!.AsObject();
        foreach (var (key, _) in producers)
        {
            var parts = key.Split('|');
            var properties = entries[parts[0]]!;
            Assert.Equal("true", (string?)properties["BuildAllProjects"]);
            if (properties["TargetFramework"] is { } framework)
                Assert.Equal(parts[1], (string?)framework);
        }

        // A stale product lock must fail before qualification.
        producers.Remove(producers.First(row => entries[row.Key.Split('|')[0]]!["TargetFramework"] != null).Key);
        Json("missing.json", producers);
        var error = Assert.Throws<InvalidDataException>(() => RuntimeMappings.Write(recipe, PathOf("missing.json"), destination, common));
        Assert.Contains("Missing multi-target producers", error.Message);
    }

    [Theory]
    [InlineData("10.0.16", "11.0.100")]
    [InlineData("10.0.16", "11.0.101")]
    [InlineData("11.0.1", "11.0.100")]
    [InlineData("11.0.1", "11.0.101")]
    public void RuntimeProjectionOmitsNativeSources(string version, string sdkVersion)
    {
        const string project = "src/managed/Library.csproj";
        const string code = "src/managed/Library.cs";
        Write(Source + "/global.json", "{}");
        Write(Source + "/eng/Versions.props", "<Project/>");
        Write(Source + "/" + project, "<Project/>");
        Write(Source + "/" + code, "public class Library {}");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(PathOf(Source + "/" + code),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Write(Source + "/src/native/library.c", "int old_value;");
        if (version == "11.0.1")
        {
            WriteResources(21);
            Write(Source + "/src/managed/CompatibilitySuppressions.xml", "<Suppressions/>");
        }

        var contract = new GraphContract(10, project, sdkVersion,
            new() { ["TargetOS"] = "linux", ["TargetArchitecture"] = "arm64" },
            ["global.json"], new() { [project] = new([project, code], []) },
            DefinitionDigests: new() { [project] = "project", ["eng/Versions.props"] = "eng" },
            Restore: new(["global.json", "eng/Versions.props", project], []));
        var baseline = Project("baseline");
        Write(Source + "/src/native/library.c", "int new_value;");
        var nativeEdit = Project("native-edit");
        Assert.NotEqual(FileDigests.Sha256Lower(PathOf("baseline.tar.gz")), FileDigests.Sha256Lower(PathOf("native-edit.tar.gz")));
        Assert.Equal(baseline, nativeEdit);

        Write(Source + "/src/native/untracked.marker", "new archive member");
        var addedNativeFile = Project("native-add");
        Assert.Equal(baseline, addedNativeFile);

        Write(Source + "/" + code, "public sealed class Library {}");
        var managedEdit = Project("managed-edit");
        Assert.Equal(baseline.Where(pair => pair.Key != "build/" + code),
            managedEdit.Where(pair => pair.Key != "build/" + code));
        Assert.NotEqual(baseline["build/" + code], managedEdit["build/" + code]);
        if (version == "11.0.1")
        {
            Assert.Contains("restore/src/managed/CompatibilitySuppressions.xml", baseline.Keys);
            Assert.Contains("build/src/managed/Resources/xlf/Strings.0.xlf", baseline.Keys);
            File.Delete(PathOf(Source + "/src/managed/Resources/xlf/Strings.0.xlf"));
            Assert.Throws<InvalidDataException>(() => RuntimeProjection.Create(PathOf(Source), version, JsonSerializer.SerializeToNode(contract)!.AsObject()));
        }

        SortedDictionary<string, string> Project(string destination)
        {
            var archive = Archive(destination);
            var extraction = PathOf(destination + "-extract");
            Directory.CreateDirectory(extraction);
            var extracted = RuntimeProjection.ExtractArchive(archive, Revision, extraction);
            var projection = RuntimeProjection.Create(extracted, version, JsonSerializer.SerializeToNode(contract)!.AsObject());
            projection.ValidateScope();
            projection.Stage(extracted, ["global.json"], ["global.json"],
                Trees(destination),
                new Dictionary<string, string> { ["global.json"] = PathOf(destination + "/root/global.json") });
            return new SortedDictionary<string, string>(Directory.EnumerateFiles(PathOf(destination), "*", SearchOption.AllDirectories)
                .ToDictionary(path => Path.GetRelativePath(PathOf(destination), path).Replace('\\', '/'),
                    path => FileDigests.Sha256Lower(path) + (OperatingSystem.IsWindows() ? "" : ":" + File.GetUnixFileMode(path))),
                StringComparer.Ordinal);
        }
    }

    [Fact]
    public void RuntimeQualificationChecksProjectionBeforeBuild()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const string version = "11.0.1";
        const string name = "Microsoft.Extensions.ProjectionFixture";
        const string project = "src/managed/" + name + ".csproj";
        Json(Source + "/global.json", new { sdk = new { version = SdkVersion } });
        Write(Source + "/" + project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <EnableDefaultNoneItems>false</EnableDefaultNoneItems>
              </PropertyGroup>
            </Project>
            """);
        Write(Source + "/src/managed/Library.cs", "public class Library {}");
        WriteResources(22);
        Write("NuGet.config", MSBuildPolicy.OfflineNuGetConfigXml);
        Write("recipe.json", """{"version":"11.0.1","architecture":"x64","evaluationItems":[],"documents":{},"multiTarget":[]}""");
        Write("common.json", """
            {
              "projectDefaults":{"properties":{"TargetArchitecture":"arm64"},"inputItems":{},"evaluationItems":[],"documents":{},"outputFiles":[]},
              "linux":{
                "evaluationItems":[],"forwardedTypeStubs":[],"analyzers":{},"multiTarget":[],"noReferenceOutput":[],
                "documents":{"src/libraries/System.Net.NameResolution/src/System.Net.NameResolution.csproj":{}}
              }
            }
            """);
        Json("outputs.json", new Dictionary<string, string[]>
        {
            [project + "|net11.0"] = ["src/managed/bin/Release/net11.0", name + ".dll", "Library"]
        });
        var archive = Archive("source");
        JsonObject Request(string root, object trees, string global) => new()
        {
            ["Version"] = version,
            ["Recipe"] = PathOf("recipe.json"),
            ["Common"] = PathOf("common.json"),
            ["Outputs"] = PathOf("outputs.json"),
            ["Packages"] = new JsonArray(),
            ["RootFiles"] = new JsonObject { ["global.json"] = PathOf(global) },
            ["Config"] = PathOf(root, "root/NuGet.config"),
            ["Inventory"] = PathOf(root, "inventory.json"),
            ["Trees"] = JsonSerializer.SerializeToNode(trees),
        };

        JsonObject Projection(string root)
        {
            var request = Request(root, Trees(root), root + "/root/global.json");
            request["Archive"] = archive;
            request["Revision"] = Revision;
            request["Overlay"] = new JsonObject { ["NuGet.config"] = PathOf("NuGet.config") };
            request["RestoreRoot"] = new JsonArray("global.json");
            request["BuildRoot"] = new JsonArray("global.json");
            return request;
        }

        var projection = Projection("projected");
        // A broken source must project successfully. Only qualification should compile it.
        const string invalid = "#error Projection must not compile";
        Write("invalid.cs", invalid);
        var overlay = projection["Overlay"]!.AsObject();
        overlay["src/managed/Library.cs"] = PathOf("invalid.cs");
        Execute("runtime-project", projection);
        Assert.Equal(invalid, Read("projected/build/src/managed/Library.cs"));
        overlay.Remove("src/managed/Library.cs");

        // Mirror Bazel's transport of individual files and tree artifacts.
        Directory.CreateDirectory(PathOf("transport"));
        Directory.CreateSymbolicLink(PathOf("transport/src"), PathOf("projected/build/src"));
        File.CreateSymbolicLink(PathOf("transport/global.json"), PathOf("projected/root/global.json"));
        File.Move(PathOf("projected/build/src/managed/Library.cs"), PathOf("transport/Library.cs"));
        File.CreateSymbolicLink(PathOf("projected/build/src/managed/Library.cs"), PathOf("transport/Library.cs"));

        var qualification = Request("projected", new { src = PathOf("transport/src"), eng = PathOf("projected/build/eng") }, "transport/global.json");
        qualification["Contract"] = PathOf("scoped.json");
        Assert.Contains("qualification Build failed", Execute("runtime-qualify", qualification, success: false));
        Write("transport/Library.cs", Read(Source + "/src/managed/Library.cs"));
        Execute("runtime-qualify", qualification);
        Assert.Equal("x64", (string?)ReadJson("scoped.json")["Properties"]!["TargetArchitecture"]);
        Assert.True((bool)ReadJson("scoped.json")["Projects"]![project]!["Configurations"]![0]!["CompilerReferencesComplete"]!);

        // Compare transported inputs with a clean projection of the original source.
        Execute("runtime-project", Projection("control"));
        var control = Request("control", new { src = PathOf("control/build/src"), eng = PathOf("control/build/eng") }, "control/root/global.json");
        control["Contract"] = PathOf("full.json");
        Execute("runtime-qualify", control);
        EqualJson(ReadJson("full.json"), ReadJson("scoped.json"));

        var inventory = ReadJson("projected/inventory.json");
        inventory["ScopeDigest"] = "stale";
        Json("stale.json", inventory);
        qualification["Inventory"] = PathOf("stale.json");
        qualification["Contract"] = PathOf("rejected.json");
        // Reject stale scope before the private build can fail on the invalid body.
        Write("transport/Library.cs", invalid);
        var reject = Execute("runtime-qualify", qualification, success: false);
        Assert.Contains("differ from the source projection inventory", reject);
        Assert.False(File.Exists(PathOf("rejected.json")));

        Directory.CreateSymbolicLink(PathOf("projected/build/src/linked"), PathOf("transport"));
        Assert.Contains("must not contain directory links", Execute("runtime-qualify", qualification, success: false));

        string Execute(string command, JsonObject request, bool success = true)
        {
            Json(command + ".json", request);
            return DotnetRun([SourceRunner, command, Dotnet, Runner, SelectedSdk, PathOf(command + ".json")]).Check(success);
        }
    }
}
