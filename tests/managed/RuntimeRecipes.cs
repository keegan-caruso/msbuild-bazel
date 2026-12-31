using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Text.Json.Nodes;
using RulesMSBuild;
using RulesMSBuild.ProjectSync;

public sealed class RuntimeRecipes : ToolFixture
{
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
        else Write("manifest", JsonSerializer.Serialize(new { members = names.ToDictionary(name => name, _ => new { token = "" }) }));
        foreach (string name in names)
            WriteAssembly(kind == "ref" ? bin + $"{name}/ref/Release/net11.0/{name}.dll" : $"framework/{name}/obj/Release/net11.0/ref/{name}.dll");
        foreach (string order in new[] { "forward", "reverse" })
        {
            Write("selection.json", JsonSerializer.Serialize(names.ToDictionary(name => name + ".csproj", name => new[] { "", name + ".dll" })));
            Command(packs, kind, PathOf(order), Root, PathOf("selection.json"), PathOf("manifest"));
            Array.Reverse(names);
        }
        foreach (string file in new[] { "FrameworkList.xml", "PlatformManifest.txt", "PackageOverrides.txt" })
            Assert.Equal(File.ReadAllBytes(PathOf("forward", "11.0.1/data", file)), File.ReadAllBytes(PathOf("reverse", "11.0.1/data", file)));
    }

    [Theory]
    [InlineData("10.0.16", 172, 54)]
    [InlineData("11.0.1", 181, 63)]
    public void ProductSelectionDrivesSync(string version, int count, int multiTarget)
    {
        var root = Path.Combine(Repository, "msbuild/source_runtime");
        var platform = Path.Combine(root, version, "linux-arm64");
        var recipe = Path.Combine(platform, "mappings.json");
        var outputs = Path.Combine(platform, "outputs.json");
        var common = Path.Combine(root, "mappings.json");
        var destination = PathOf("expanded.json");
        var projects = RuntimeMappings.Write(recipe, outputs, destination, common);
        var mapping = JsonNode.Parse(Read("expanded.json"))!;
        var entries = mapping["entryProperties"]!.AsObject();
        Assert.Equal(count, projects.Length);
        Assert.Equal(projects, entries.Select(entry => entry.Key));
        Assert.Equal(multiTarget, entries.Count(entry => entry.Value!["TargetFramework"] != null));
        Assert.True((bool)mapping["projectDefaults"]!["preparedRestore"]!);
        Assert.Equal("linux", (string?)mapping["projectDefaults"]!["properties"]!["TargetOS"]);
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
        Write("missing.json", producers.ToJsonString());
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
        const string revision = "fixture";
        const string source = "runtime-" + revision;
        Write(source + "/global.json", "{}");
        Write(source + "/eng/Versions.props", "<Project/>");
        Write(source + "/" + project, "<Project/>");
        Write(source + "/" + code, "public class Library {}");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(PathOf(source + "/" + code),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Write(source + "/src/native/library.c", "int old_value;");
        if (version == "11.0.1")
        {
            for (var index = 0; index < 21; index++)
            {
                Write($"{source}/src/managed/Resources/xlf/Strings.{index}.xlf", "<xliff/>");
            }
            Write(source + "/src/managed/CompatibilitySuppressions.xml", "<Suppressions/>");
        }

        var contract = new GraphContract(10, project, sdkVersion,
            new() { ["TargetOS"] = "linux", ["TargetArchitecture"] = "arm64" },
            ["global.json"], new() { [project] = new([project, code], []) },
            DefinitionDigests: new() { [project] = "project", ["eng/Versions.props"] = "eng" },
            Restore: new(["global.json", "eng/Versions.props", project], []));
        var baseline = Project("baseline");
        Write(source + "/src/native/library.c", "int new_value;");
        var nativeEdit = Project("native-edit");
        Assert.NotEqual(FileDigests.Sha256Lower(PathOf("baseline.tar.gz")), FileDigests.Sha256Lower(PathOf("native-edit.tar.gz")));
        Assert.Equal(baseline, nativeEdit);

        Write(source + "/src/native/untracked.marker", "new archive member");
        var addedNativeFile = Project("native-add");
        Assert.Equal(baseline, addedNativeFile);

        Write(source + "/" + code, "public sealed class Library {}");
        var managedEdit = Project("managed-edit");
        Assert.Equal(baseline.Where(pair => pair.Key != "build/" + code),
            managedEdit.Where(pair => pair.Key != "build/" + code));
        Assert.NotEqual(baseline["build/" + code], managedEdit["build/" + code]);
        if (version == "11.0.1")
        {
            Assert.Contains("restore/src/managed/CompatibilitySuppressions.xml", baseline.Keys);
            Assert.Contains("build/src/managed/Resources/xlf/Strings.0.xlf", baseline.Keys);
            File.Delete(PathOf(source + "/src/managed/Resources/xlf/Strings.0.xlf"));
            Assert.Throws<InvalidDataException>(() => RuntimeProjection.Create(PathOf(source), version, contract));
        }

        SortedDictionary<string, string> Project(string destination)
        {
            var archive = PathOf(destination + ".tar.gz");
            using (var gzip = new GZipStream(File.Create(archive), CompressionLevel.Fastest))
            {
                TarFile.CreateFromDirectory(PathOf(source), gzip, includeBaseDirectory: true);
            }
            var extraction = PathOf(destination + "-extract");
            Directory.CreateDirectory(extraction);
            var extracted = RuntimeProjection.ExtractArchive(archive, revision, extraction);
            var projection = RuntimeProjection.Create(extracted, version, contract);
            projection.ValidateScope();
            projection.Stage(extracted, ["global.json"], ["global.json"],
                new Dictionary<string, string>
                {
                    ["restore/src"] = PathOf(destination + "/restore/src"),
                    ["restore/eng"] = PathOf(destination + "/restore/eng"),
                    ["build/src"] = PathOf(destination + "/build/src"),
                    ["build/eng"] = PathOf(destination + "/build/eng"),
                },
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
        const string revision = "fixture";
        const string source = "runtime-" + revision;
        const string name = "Microsoft.Extensions.ProjectionFixture";
        const string project = "src/managed/" + name + ".csproj";
        Write(source + "/global.json", JsonSerializer.Serialize(new { sdk = new { version = SdkVersion } }));
        Write(source + "/" + project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <EnableDefaultNoneItems>false</EnableDefaultNoneItems>
              </PropertyGroup>
            </Project>
            """);
        Write(source + "/src/managed/Library.cs", "public class Library {}");
        for (var index = 0; index < 22; index++)
        {
            Write($"{source}/src/managed/Resources/xlf/Strings.{index}.xlf", "<xliff/>");
        }
        Write("NuGet.config", MSBuildPolicy.OfflineNuGetConfigXml);
        Write("recipe.json", """{"version":"11.0.1","evaluationItems":[],"documents":{},"multiTarget":[]}""");
        Write("common.json", """
            {
              "projectDefaults":{"properties":{"TargetArchitecture":"arm64"},"inputItems":{},"evaluationItems":[],"documents":{},"outputFiles":[]},
              "linux":{
                "evaluationItems":[],"forwardedTypeStubs":[],"analyzers":{},"multiTarget":[],"noReferenceOutput":[],
                "documents":{"src/libraries/System.Net.NameResolution/src/System.Net.NameResolution.csproj":{}}
              }
            }
            """);
        Write("outputs.json", JsonSerializer.Serialize(new Dictionary<string, string[]>
        {
            [project + "|net11.0"] = ["src/managed/bin/Release/net11.0", name + ".dll", "Library"]
        }));
        var archive = PathOf("source.tar.gz");
        using (var output = new GZipStream(File.Create(archive), CompressionLevel.Fastest))
        {
            TarFile.CreateFromDirectory(PathOf(source), output, includeBaseDirectory: true);
        }
        var shared = new JsonObject
        {
            ["Version"] = version,
            ["Recipe"] = PathOf("recipe.json"),
            ["Common"] = PathOf("common.json"),
            ["Outputs"] = PathOf("outputs.json"),
            ["Packages"] = new JsonArray(),
        };
        var projection = (JsonObject)shared.DeepClone();
        projection["Archive"] = archive;
        projection["Revision"] = revision;
        projection["Overlay"] = new JsonObject { ["NuGet.config"] = PathOf("NuGet.config") };
        projection["RestoreRoot"] = new JsonArray("global.json");
        projection["BuildRoot"] = new JsonArray("global.json");
        projection["RootFiles"] = new JsonObject { ["global.json"] = PathOf("projected/root/global.json") };
        projection["Config"] = PathOf("projected/root/NuGet.config");
        projection["Inventory"] = PathOf("projected/inventory.json");
        projection["Trees"] = new JsonObject
        {
            ["restore/src"] = PathOf("projected/restore/src"),
            ["restore/eng"] = PathOf("projected/restore/eng"),
            ["build/src"] = PathOf("projected/build/src"),
            ["build/eng"] = PathOf("projected/build/eng"),
        };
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

        var qualification = (JsonObject)shared.DeepClone();
        qualification["Trees"] = new JsonObject { ["src"] = PathOf("transport/src"), ["eng"] = PathOf("projected/build/eng") };
        qualification["RootFiles"] = new JsonObject { ["global.json"] = PathOf("transport/global.json") };
        qualification["Config"] = projection["Config"]!.DeepClone();
        qualification["Inventory"] = projection["Inventory"]!.DeepClone();
        qualification["Contract"] = PathOf("scoped.json");
        Assert.Contains("qualification Build failed", Execute("runtime-qualify", qualification, success: false));
        Write("transport/Library.cs", Read(source + "/src/managed/Library.cs"));
        Execute("runtime-qualify", qualification);
        Assert.True((bool)JsonNode.Parse(Read("scoped.json"))!["Projects"]![project]!["Configurations"]![0]!["CompilerReferencesComplete"]!);

        // Compare transported inputs with a clean projection of the original source.
        projection["RootFiles"]!["global.json"] = PathOf("control/root/global.json");
        projection["Config"] = PathOf("control/root/NuGet.config");
        projection["Inventory"] = PathOf("control/inventory.json");
        foreach (var stage in projection["Trees"]!.AsObject().Select(pair => pair.Key).ToArray())
            projection["Trees"]![stage] = PathOf("control/" + stage);
        Execute("runtime-project", projection);
        var control = (JsonObject)shared.DeepClone();
        control["Trees"] = new JsonObject { ["src"] = PathOf("control/build/src"), ["eng"] = PathOf("control/build/eng") };
        foreach (string field in new[] { "RootFiles", "Config", "Inventory" }) control[field] = projection[field]!.DeepClone();
        control["Contract"] = PathOf("full.json");
        Execute("runtime-qualify", control);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Read("full.json")), JsonNode.Parse(Read("scoped.json"))));

        var inventory = JsonNode.Parse(Read("projected/inventory.json"))!;
        inventory["ScopeDigest"] = "stale";
        Write("stale.json", inventory.ToJsonString());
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
            Write(command + ".json", request.ToJsonString());
            var result = Run(Dotnet, [Runner, command, SelectedSdk, PathOf(command + ".json")]);
            var log = result.Stdout + result.Stderr;
            Assert.True((result.Code == 0) == success, log);
            return log;
        }
    }
}
