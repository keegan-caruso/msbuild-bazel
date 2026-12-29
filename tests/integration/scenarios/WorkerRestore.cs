using System.IO.Compression;

internal sealed partial class Scenario
{
    void RestoreInputs()
    {
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
            msbuild_sync(name="sync",projects=["P0/P0.csproj"],mappings="producer.json",package_build=True)
            """ + "\n");
        Write("producer.json", """{"projectDefaults":{"preparedRestore":true}}""");
        void Producer(int value) => Write(WCode, $"public class P0 {{ public const int Value = {value}; }}\n");
        Producer(1);
        WorkerSync();
        File.Move(Contract, "producer.generated.json");
        Write("producer.generated.bzl", Read(GraphDefs).Replace(Contract, "producer.generated.json"));
        Delete(GraphDefs);
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_output")
            load(":producer.generated.bzl", producer_graph="app_graph")
            producer_graph(name="producer",linux_stable_paths=True)
            msbuild_graph_output(name="references",graph=":producer",path="P0/bin/Release/net10.0",directory=True)
            msbuild_sync(name="sync",projects=["Use/Use.csproj"],mappings="consumer.json",package_build=True,build_inputs={":references":"refs"})
            """ + "\n");
        const string use = "Use/Use.csproj";
        Write(use, """
            <Project Sdk="Microsoft.NET.Sdk">
            <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType>
            <ProducerPresent Condition="Exists('$(MSBuildThisFileDirectory)../refs/P0.dll')">yes</ProducerPresent></PropertyGroup>
            <ItemGroup><Reference Include="P0" HintPath="../refs/P0.dll" /><ProducerFiles Include="../refs/*.dll" /></ItemGroup>
            <Target Name="RestoreLayout" BeforeTargets="Restore"><WriteLinesToFile File="obj/layout.txt" Lines="$(ProducerPresent);@(ProducerFiles->'%(Filename)')" Overwrite="true" /></Target>
            </Project>
            """);
        Write("Use/Code.cs", "System.Console.WriteLine(P0.Value);");
        WorkerWrite("consumer.json", new { projectDefaults = new { preparedRestore = true, restoreOutputs = new[] { "Use/obj/layout.txt" },
            evaluationItems = new[] { "ProducerFiles" }, documents = WorkerDocs(use, "RestoreLayout") } });
        WorkerSync();
        Append(BuildFile, """
            load(":graph.generated.bzl", consumer_graph="app_graph")
            consumer_graph(name="consumer",linux_stable_paths=True)
            msbuild_graph_binary(name="app",graph=":consumer",project="Use/Use.csproj")
            """ + "\n");
        const string prepared = "bazel-bin/consumer_restore.restore/prepared/", layout = prepared + "Use/obj/layout.txt",
            dll = "bazel-bin/consumer.graph/workspace/Use/bin/Release/net10.0/Use.dll";
        void Build(string step, int value, bool? hit)
        {
            var log = $"{Temp}/{step}.actions.json";
            WorkerRun(value, flags: [.. WorkerFlags, "--execution_log_json_file=" + log]);
            Check(Read(layout).TrimEnd('\n') == "yes\nP0", "Restore layout " + step);
            if (hit is null) return;
            var rows = Actions(log).Where(a => (string?)a["mnemonic"] == "MSBuildGraphRestore" &&
                (string?)a["targetLabel"] == "//:consumer_restore").ToArray();
            Check((hit.Value || rows.Length == 1) && rows.All(a => ((bool?)a["cacheHit"] ?? false) == hit), "Restore cache " + step);
        }
        Build("seed", 1, false);
        var seed = Hash(layout);
        Producer(2);
        Build("api", 2, true);
        var api = Hash(dll);
        WorkerClean();
        Build("fresh", 2, null);
        Check(Hash(dll) == api && Hash(layout) == seed, "Producer edit changed fresh products");
        JsonNode Files() => Json(prepared + "manifest.json")["Files"]!;
        var original = Files();
        Replace(BuildFile, "build_inputs=", "inputs=");
        WorkerSync();
        Build("conservative", 2, false);
        Check(JsonNode.DeepEquals(original, Files()), "Conservative restore manifest");
        Producer(3);
        Build("conservative-api", 3, false);
        Check((int)Json("bazel-bin/consumer.graph/report.json")["evaluatedProjects"]! >= 1, "Missing evaluation");
    }

    void PackageCopies()
    {
        Copy(BuildFile + ".in", BuildFile);
        Copy(SdkRoot(), Scratch + "/package-sdk");
        var package = Scratch + "/package";
        Write(package + "/Package.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>P0</AssemblyName></PropertyGroup></Project>
            """ + "\n");
        Write(package + "/Code.cs", "public class P0 { public static int Value() => 7; }\n");
        Run(Scratch + "/package-sdk/dotnet", "build", package + "/Package.csproj", "-c", "Release", "-p:UseSharedCompilation=false");
        var dll = package + "/bin/Release/net10.0/P0.dll";
        const string archive = "fixture.copy.1.0.0.nupkg", lib = "lib/net10.0/P0.dll", wrong = "tools/wrong/P0.dll";
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using (var text = new StreamWriter(zip.CreateEntry("Fixture.Copy.nuspec").Open()))
                text.Write("<package><metadata><id>Fixture.Copy</id><version>1.0.0</version><authors>fixture</authors><description>fixture</description></metadata></package>");
            zip.CreateEntryFromFile(dll, lib);
            zip.CreateEntryFromFile(package + "/obj/Release/net10.0/ref/P0.dll", wrong);
        }
        WorkerProperty(W1, "<CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>");
        Replace(W1, "Include=\"../P0/P0.csproj\"", "Include=\"../P0/P0.csproj\" ReferenceOutputAssembly=\"false\"");
        Replace(W1, "</ItemGroup>", """<PackageReference Include="Fixture.Copy" Version="1.0.0" /></ItemGroup>""");
        string original = Read("P2/Code.cs");
        VerifyCopies(inferCopies: true);
        Write("P2/Code.cs", original);
        VerifyCopies(inferCopies: false);

        void VerifyCopies(bool inferCopies)
        {
            // Explicit copies must also exercise the SDK selection enabled by package_build.
            var options = inferCopies ? "resolve_references=True," : "";
            Write(BuildFile, $$"""
                load("@rules_msbuild//msbuild:defs.bzl","msbuild_nuget_package","msbuild_package_lock")
                load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")
                msbuild_nuget_package(name="package",package_id="Fixture.Copy",version="1.0.0",archive="{{archive}}",archive_sha256="{{Hash(archive)}}",content_hash="{{Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(archive)))}}")
                msbuild_package_lock(name="packages",packages=[":package"])
                msbuild_sync(name="sync",package_build=True,{{options}}package_lock=":packages",projects=["P2/P2.csproj"],mappings="copies.json")
                """ + "\n");
            const string root = ".nuget/fixture.copy/1.0.0/";
            var bindings = new JsonObject();
            string[] consumers = ["P1", "P2"];
            if (!inferCopies)
                foreach (var p in consumers)
                    bindings[$"{p}/{p}.csproj"] = new JsonObject { ["dependencyCopies"] =
                        new JsonObject { [$"{p}/bin/$(Configuration)/net10.0/P0.dll"] = root + lib } };
            WorkerWrite("copies.json", new { projectDefaults = new { referenceBoundary = true, preparedRestore = true }, projects = bindings });
            WorkerSync();
            if (!inferCopies)
            {
                var valid = Read("copies.json");
                Replace("copies.json", "fixture.copy/1.0.0/", "fixture.copy/9.0.0/");
                Contains(Fails("run", "//:sync"), "prepared locked package");
                Write("copies.json", valid);
                WorkerSync();
            }
            WorkerApp();
            WorkerRun(7);
            string Output(string p) => $"{GraphWorkspace}/{p}/bin/Release/net10.0/P0.dll";
            var modes = consumers.ToDictionary(p => p, p => FileModeBits(Output(p)));
            Write("P2/Code.cs", "System.Console.WriteLine(P1.Value() + 1);\n");
            WorkerRun(8, 3);
            foreach (var p in consumers)
                Check(Hash(Output(p)) == Hash(dll) && FileModeBits(Output(p)) == modes[p], p + " package copy");
            Check(Hash(Output("P0")) != Hash(dll), "Assembly name collision");
            WorkerFresh(8);
            if (inferCopies) return;
            Replace("copies.json", lib, wrong);
            var graph = Hash(Contract);
            Contains(Fails("run", "//:sync"), "Explicit dependency copy differs from SDK selection");
            Check(Hash(Contract) == graph, "Sync published invalid graph");
            var contract = Json(Contract);
            var copies = contract["Projects"]![W1]!["Configurations"]![0]!["DependencyCopies"]!;
            const string destination = "P1/bin/Release/net10.0/P0.dll";
            Check((string)copies[destination]! == root + lib, copies.ToString());
            copies[destination] = root + wrong;
            Save(Contract, contract);
            Contains(Fails(["run", "//:app", .. WorkerFlags]), "Declared dependency copy does not match its producer");
        }
    }
}
