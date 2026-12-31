internal sealed partial class Scenario
{
    private string InitModule(string module) =>
        FixtureSdk(module, $"version = \"11.0.101\", platforms = [\"{Rid}\"],");

    public void Init()
    {
        const string init = "@rules_msbuild//:init", mappings = "mappings.json";
        var original = Read(ModuleFile);
        Write(ModuleFile, InitModule(original));
        Delete(GraphDefs, Contract);
        void Reject(string error, params string[] args) => Contains(Fails(["run", init, "--", ..args]), error);
        void VerifySync() => Bazel("run", "//:sync", "--", "--check");

        Reject("Refusing to replace BUILD.bazel");
        Check(!File.Exists(Contract), "Rejected init published a graph");
        Delete(BuildFile);
        Bazel("run", init);
        Contains(Read(BuildFile), """exports_files(["global.json"])""");
        Reject("Refusing to replace graph.generated.json");
        VerifySync();
        if (!OperatingSystem.IsWindows())
        {
            InitMaintenance(original);
            Write(ModuleFile, InitModule(original));
            VerifySync();
        }
        Contains(BazelStdout("run", "//:app"), Greeting);
        Bazel("test", "//:tests", "--test_output=errors");

        Delete(BuildFile, GraphDefs, Contract);
        Bazel("run", init, "--", "--project", LibraryProject);
        Bazel("build", "//:workspace", "//:app");
        Check(!BazelStdout("query", "//:all").Contains("//:app_publish"), "Library produced a publish target");
        Delete(BuildFile, GraphDefs, Contract);
        Copy("App", "Worker");
        File.Move("Worker/App.csproj", "Worker/Worker.csproj");
        Bazel("run", init, "--", "--workspace");
        VerifySync();
        Bazel("build", "//:workspace", "//:library", "//:app_publish", "//:worker_publish");
        Check(File.Exists("bazel-bin/app_publish.layout/App.dll"), "Missing published app");
        if (!OperatingSystem.IsWindows())
        {
            Copy("Tests", "Extra.Tests");
            File.Move("Extra.Tests/Tests.csproj", "Extra.Tests/Extra.Tests.csproj");
            Bazel("run", "//:update");
            Contains(Read(BuildFile), "\"extra_tests\":\"Extra.Tests/Extra.Tests.csproj\"");
            var suite = BazelStdout("query", "tests(//:tests)");
            Contains(suite, "//:extra_tests");
            Contains(suite, "//:project_tests");
            Bazel("test", "//:tests");
            Delete("Extra.Tests");
            Bazel("run", "//:update");
            var generated = Read(BuildFile);
            Check(!generated.Contains("Extra.Tests"), "Removed project still present");
            Append(BuildFile, "# local edit\n");
            Contains(Fails("run", "//:update"), "Edited BUILD.bazel");
            Contains(Read(BuildFile), "# local edit");
            Write(BuildFile, generated);
        }
        Contains(BazelStdout("run", "//:worker"), Greeting);
        Delete(BuildFile, GraphDefs, Contract);
        Write("sample.slnx", """<Solution><Project Path="App/App.csproj" /><Project Path="Worker/Worker.csproj" /></Solution>""");
        Bazel("run", init, "--", "--solution", "sample.slnx");
        Contains(Read(BuildFile), "Worker/Worker.csproj");
        Contains(Read(BuildFile), """libraries = {"library":"Library/Library.csproj"}""");
        VerifySync();
        Bazel("build", "//:workspace");
        if (OperatingSystem.IsWindows()) return;
        InitTraversal();
        Delete("Worker");

        Delete(BuildFile, GraphDefs, Contract);
        const string versions = "Directory.Packages.props", targets = "Directory.Build.targets";
        Replace(LibraryProject, "</Project>", """<ItemGroup><PackageReference Include="Newtonsoft.Json" /></ItemGroup></Project>""");
        Write(versions, """<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup></Project>""");
        Reject("authored root NuGet.Config");
        Write("NuGet.Config", FeedXml);
        Write(targets, """<Project><Target Name="CheckContract" BeforeTargets="CoreCompile"><Error Condition="'$(NBGV_CacheMode)' != 'None'" Text="Missing mapped property"/></Target></Project>""" + "\n");
        Replace(LibraryProject, "</Project>", """<ItemGroup><Folder Include="Properties/" /></ItemGroup></Project>""");
        Write("version.json", "1\n");
        var documents = new Dictionary<string, object> { [targets] = new { sha256 = Hash(targets), targets = new[] { "CheckContract" }, inputs = new[] { "version.json" } } };
        var projects = new Dictionary<string, object> { [LibraryProject] = new { evaluationItems = new[] { "Folder" } } };
        Write(mappings, JsonSerializer.Serialize(new { projectDefaults = new { properties = new { NBGV_CacheMode = "None" }, documents }, projects }));
        Append(targets, "<!-- changed -->\n");
        Reject("Custom document contract changed", "--mappings", mappings);
        Check(!File.Exists(Inventory) && !File.Exists(BuildFile), "Rejected init published files");
        Replace(targets, "<!-- changed -->\n", "");
        Bazel("run", init, "--", "--mappings", mappings);
        Contains(Read(BuildFile), "mappings = \"mappings.json\"");
        Contains(Read(Contract), "\"version.json\"");
        Contains(Read(Inventory), "\"NBGV_CacheMode\"");
        Contains(Read(ModuleFile), "nuget.lock(");
        Contains(Read(BuildFile), "@nuget//:packages");
        Check(new FileInfo(LibraryLock).Length > 0 && new FileInfo(Inventory).Length > 0, "Empty package locks");
        VerifySync();
        Bazel("run", "//:app");
        Bazel("test", "//:tests");
        Replace(versions, "13.0.3", "13.0.2");
        Bazel("run", "//:update");
        Contains(Read(LibraryLock), "13.0.2");
        VerifySync();
    }

    private void InitTraversal()
    {
        const string global = "global.json", module = "MODULE.bazel", app = "App/App.csproj";
        var saved = new[] { global, module, app }.ToDictionary(path => path, Read);
        Delete("BUILD.bazel", Contract, "graph.generated.bzl");
        var config = Json(global);
        config["msbuild-sdks"] = new JsonObject { ["Microsoft.Build.Traversal"] = "4.1.82" };
        Save(global, config);
        Write("NuGet.Config", FeedXml);
        Write("dirs.proj", """
            <Project Sdk="Microsoft.Build.Traversal">
              <PropertyGroup><TraversalGlobalProperties>Flavor=Blue</TraversalGlobalProperties></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="App/App.csproj" AdditionalProperties="Executable=true"/>
                <ProjectReference Include="Tests/Tests.csproj" AdditionalProperties="Executable=true"/>
                <ProjectReference Include="Worker/Worker.csproj" Condition="'$(Configuration)'=='Debug'" AdditionalProperties="Executable=true"/>
              </ItemGroup>
            </Project>
            """);
        Replace(app, "<OutputType>", """<OutputType Condition="'$(Flavor)'=='Blue' and '$(Executable)'=='true'">""");
        Bazel("run", "@rules_msbuild//:init", "--", "--traversal", "dirs.proj");
        var build = Read("BUILD.bazel");
        Contains(build, """entry = "dirs.proj",""");
        Contains(build, """apps = {"app":"App/App.csproj"}""");
        Contains(build, """libraries = {"library":"Library/Library.csproj"}""");
        Contains(build, """tests = {"project_tests":"Tests/Tests.csproj"}""");
        Check(!build.Contains("Worker"), "Inactive Traversal reference");
        Check(PackageVersions(Json(Inventory)).Contains("Microsoft.Build.Traversal/4.1.82"), Inventory);
        Bazel("run", "//:sync", "--", "--check");
        Replace("dirs.proj", "Debug", "Release");
        Bazel("run", "//:update");
        Contains(Read("BUILD.bazel"), "\"worker\":\"Worker/Worker.csproj\"");
        Check(Json(Contract)["Entries"]!.AsArray().Single()!.GetValue<string>() == "dirs.proj", "Flattened Traversal entry");
        Bazel("run", "//:sync", "--", "--check");
        Bazel("build", "//:workspace");
        foreach (var path in Json(Inventory)["lockFiles"]!.AsArray()) Delete(path!.GetValue<string>());
        Delete(Inventory, "dirs.proj", "NuGet.Config");
        foreach (var (path, content) in saved) Write(path, content);
    }

    private void InitMaintenance(string module)
    {
        const string global = "global.json", defs = "graph.generated.bzl", bazel = "RULES_MSBUILD_BAZEL";
        string history = Scratch + "/history", hit = Scratch + "/hit";
        void Launcher(string body)
        {
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            var path = Scratch + "/launcher";
            Write(path, "#!/bin/sh\n" + body + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable(bazel, path);
        }
        string command = $"exec \"{Env("BIT_BAZEL_BINARY")}\" --nosystem_rc --nohome_rc --noworkspace_rc";
        Environment.SetEnvironmentVariable("RULES_MSBUILD_EXPLAIN_DIR", history);
        Launcher($"{command} \"--output_base={OutputBase}\" \"$@\"");
        Contains(BazelStdout("run", "//:explain"), "MSBuildGraph //:graph");
        Contains(BazelStdout("run", "//:explain"), "No recorded actions");
        Append("Library/Message.cs", "// explain\n");
        Contains(BazelStdout("run", "//:explain"), "changed Library/Message.cs");
        Write(hit, """{"targetLabel":"//:graph","mnemonic":"MSBuildGraph","runner":"remote","cacheHit":true,"listedOutputs":["out"],"inputs":[],"commandArgs":["secret"]}""");
        var result = BazelStdout("run", "//:explain", "--", hit, hit);
        Contains(result, "cache hit (remote)");
        Check(!Directory.EnumerateFiles(history, "*.json").Select(Read).Append(result).Any(s => s.Contains("secret")),
            "Command arguments leaked into history or output");
        Append("Library/Message.cs", "// profile\n");
        string trace = Scratch + "/trace.json", actions = Scratch + "/actions.bin";
        Bazel("build", "//:app", "--profile=" + trace, "--execution_log_compact_file=" + actions);
        Check(Json(trace)["traceEvents"]!.AsArray().OfType<JsonObject>().Any(e =>
            (string?)e["cat"] == "action processing" && (string?)e["args"]?["mnemonic"] == "MSBuildGraph"),
            "Bazel profile omitted MSBuildGraph");
        Check(new FileInfo(actions).Length > 0, "Empty compact execution log");

        Launcher(command + " \"$@\"");
        Append(defs, "# stale\n");
        var stale = Hash(defs);
        Contains(Fails("run", "//:update", "--", "--check"), "Stale workspace");
        Check(Hash(defs) == stale, "Check rewrote generated rules");
        Bazel("run", "//:update");
        Write("MODULE.bazel", module);
        var before = (Hash(global), Hash(Contract));
        Contains(Fails("run", "//:upgrade", "--", "--sdk", "invalid"), "valid --sdk");
        Check(before == (Hash(global), Hash(Contract)), "Invalid upgrade modified workspace");
        Bazel("run", "//:upgrade", "--", "--sdk", "11.0.101");
        Check(before.Item1 == Hash(global), "Upgrade changed an identical pin");
        var rules = Hash(defs);
        Launcher("echo '# partial' >> graph.generated.bzl\nexit 1");
        Contains(Fails("run", "//:upgrade", "--", "--sdk", "11.0.102"), "No workspace files published");
        Check(before.Item1 == Hash(global) && rules == Hash(defs), "Failed upgrade modified workspace");
        Launcher(command + " \"$@\"");
    }
}
