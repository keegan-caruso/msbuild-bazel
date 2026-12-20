internal sealed partial class Scenario
{
    void CachedSync()
    {
        Write("Extra.input", "public static class Extra { public static int Value() => 1; }\n");
        Write(WCode, "public class P0 { public static int Value() => Extra.Value(); }\n");
        WorkerNode(W0, """<ItemGroup><Compile Include="../inputs/Extra.cs" /></ItemGroup>""");
        Write(DirectoryTargets, """
            <Project><Target Name="ShellProbe" BeforeTargets="CoreCompile"><Exec Command="sh -c &quot;exit 0&quot;" /></Target></Project>
            """ + "\n");
        WorkerWrite("mappings.json", new { projectDefaults = new { referenceBoundary = true,
            properties = new { DefineConstants = "FIRST" }, documents = WorkerDocs(DirectoryTargets, "ShellProbe") } });
        Write("NuGet.Config", """
            <configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>
            """ + "\n");
        Write("producer.bzl", """
            def _tree(ctx):
                output = ctx.actions.declare_directory(ctx.label.name + ".tree")
                ctx.actions.run_shell(inputs=[ctx.file.src], outputs=[output], arguments=[ctx.file.src.path, output.path], command='mkdir -p "$2"; cp "$1" "$2/Extra.cs"')
                return [DefaultInfo(files=depset([output]))]
            source_tree = rule(implementation=_tree, attrs={"src": attr.label(allow_single_file=True)})
            """ + "\n");
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
            load(":producer.bzl", "source_tree")
            source_tree(name="extra", src="Extra.input")
            msbuild_sync(name="baseline", projects=["P2/P2.csproj"], mappings="mappings.json", inputs={":extra":"inputs"}, package_build=True, resolve_references=True)
            msbuild_sync(name="sync", projects=["P2/P2.csproj"], mappings="mappings.json", inputs={":extra":"inputs"}, srcs=glob(["P*/**", "global.json", "Directory.Build.*", "NuGet.Config"]), package_build=True, resolve_references=True)
            """ + "\n");
        string Log(string step) => $"{Temp}/{step}.actions.json";
        void Prepare(string step, int count, bool publish = false, bool stale = false, bool profile = false)
        {
            var command = new List<string> { "run", "//:sync", "--execution_log_json_file=" + Log(step) };
            if (profile) command.Add("--action_env=RULES_MSBUILD_SYNC_PROFILE=1");
            command.Add("--");
            if (!publish) command.Add("--check");
            var output = stale ? Fails(command.ToArray()) : Bazel(command.ToArray());
            if (profile)
            {
                Contains(output, "\"phase\":\"private-build\"");
                Contains(output, "\"phase\":\"sync-total\"");
            }
            var actions = Actions(Log(step)).Where(a => (string?)a["mnemonic"] == "MSBuildSyncPrepare").ToArray();
            Check(actions.Length == count, step + " preparations " + actions.Length);
            foreach (var action in actions)
            {
                var args = action["commandArgs"]!;
                Check(Path.GetFileName((string)args[0]!) == "dotnet" && Path.GetFileName((string)args[1]!) == "ProjectSync.dll"
                    && (string)args[2]! == "prepare" && ((string)args[4]!).EndsWith("/sync.sync-prepared"), args.ToString());
                Check(Json("bazel-bin/sync.sync-stage.json").AsArray().Any(f => (bool)f!["tree"]!), step + " lost tree");
            }
        }
        void RejectThenPublish(string step)
        {
            Prepare(step, 1, stale: true);
            Prepare(step + "-publish", 0, publish: true);
        }
        void Baseline(string step, bool publish)
        {
            Bazel("run", "//:baseline");
            var original = WorkerOutputs();
            Prepare(step, 1, publish);
            Check(original == WorkerOutputs(), step + " baseline mismatch");
            Prepare(step + "-warm", 0);
        }
        Baseline("cold", true);
        Replace(WCode, "Extra.Value()", "Extra.Value() + 1");
        Prepare("body", 1);
        Prepare("body-warm", 0);
        Replace("Extra.input", "=> 1;", "=> 2;");
        Prepare("producer", 1);
        Replace(DirectoryProps, "</LangVersion>", "</LangVersion><DefineConstants>ROOT</DefineConstants>");
        RejectThenPublish("props");
        Replace("mappings.json", "FIRST", "SECOND");
        RejectThenPublish("mappings");
        WorkerProperty(W1, "<ProduceReferenceAssembly>false</ProduceReferenceAssembly>");
        RejectThenPublish("definition");
        WorkerImplementation();
        Write("P0/Added.cs", "public class Added {}\n");
        RejectThenPublish("membership");
        Check(WorkerConfig(W0)["Inputs"]!.AsArray().Any(x => (string)x! == "P0/Added.cs"), "Missing source");
        var current = WorkerOutputs();
        Bazel("run", "//:baseline");
        Check(current == WorkerOutputs(), "Baseline differs");
        var syncBuild = Read(BuildFile);
        WorkerApp("");
        WorkerRun(3, flags: ["--disk_cache=", "--remote_cache="]);
        Write(BuildFile, syncBuild);
        var body = Read(WCode);
        Write(WCode, "not valid C#\n");
        Contains(Fails("run", "//:sync"), "qualification Build failed");
        Check(current == WorkerOutputs(), "Broken build replaced contracts");
        Write(WCode, body);
        Prepare("recovered", 1);
        var defs = Read(GraphDefs);
        Write(GraphDefs, "# Authored content\n");
        Contains(Fails("run", "//:sync"), "Refusing to overwrite");
        Check(Hash(Contract) == current.Item1, "Partial publication");
        Write(GraphDefs, defs);
        Contains(Fails("run", "//:sync", "--", "--configuration", "Debug"), "accepts only --check");
        var project = Read(W0);
        Write("Undeclared.cs", "public class Undeclared {}\n");
        WorkerNode(W0, """<ItemGroup><Compile Include="../Undeclared.cs" /></ItemGroup>""");
        Contains(Fails("run", "//:sync"), "input does not exist and has no project producer: Undeclared.cs");
        Check(current == WorkerOutputs(), "Missing input replaced contracts");
        Write(W0, project);
        WorkerNode(W0, """<ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>""");
        Append(BuildFile, """
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_nuget_update")
            msbuild_nuget_update(name="update_packages", projects=["P2/P2.csproj"], mappings="mappings.json")
            """ + "\n");
        Bazel("run", "//:update_packages");
        Append("MODULE.bazel", """
            packages=use_extension("@rules_msbuild//msbuild:nuget.bzl", "nuget")
            packages.lock(name="packages", lockfile="//:nuget.lock.json")
            use_repo(packages,"packages")
            """ + "\n");
        Replace(BuildFile, "package_build=True", "package_lock=\"@packages//:packages\", package_build=True");
        Baseline("packages", false);
        var valid = Read(BuildFile);
        foreach (var (name, srcs, error) in new[] { ("bad_generated", "\":extra\"", "use inputs for producers"), ("bad_empty", "", "requires a nonempty srcs") })
        {
            Append(BuildFile, $"msbuild_sync(name=\"{name}\", projects=[\"P2/P2.csproj\"], srcs=[{srcs}])\n");
            Contains(Fails("build", "//:" + name), error);
            Write(BuildFile, valid);
        }
        Prepare("profile", 1, profile: true);
    }
}
