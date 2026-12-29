internal sealed partial class Scenario
{
    void CompilerInputs()
    {
        WorkerReferences(resolved: false);
        RestoreFixture();
        WorkerReferences(resolved: true);
    }

    void WorkerReferences(bool resolved)
    {
        const string drop = """<Target Name="DropUnusedCompilerReference" BeforeTargets="FindReferenceAssembliesForReferences"><ItemGroup><ReferencePath Remove="@(ReferencePath)" Condition="'%(Filename)' == 'P0'" /></ItemGroup></Target>""";
        const string late = """<Target Name="LateAnalyzerBookkeeping" AfterTargets="Build"><ItemGroup><ProjectReference Include="../P0/P0.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /></ItemGroup></Target>""";
        WorkerNode(W2, resolved ? drop + late : drop);
        Copy(BuildFile + ".in", BuildFile);
        var config = resolved ? "resolved.json" : "compiler.json";
        var options = resolved ? ", package_build = True, resolve_references = True" : "";
        Replace(BuildFile, "projects = [\"P2/P2.csproj\"]", $"projects = [\"P2/P2.csproj\"], mappings = \"{config}\"{options}");
        void Mapping(string mode)
        {
            var projects = new JsonObject();
            var mapping = new JsonObject { ["projects"] = projects };
            var consumer = new JsonObject();
            if (resolved)
                mapping["projectDefaults"] = new JsonObject { ["referenceBoundary"] = true, ["preparedRestore"] = true };
            else
            {
                JsonObject Binding(params string[] names) => new()
                {
                    ["referenceBoundary"] = true, ["compilerReferencesComplete"] = true,
                    ["compilerReferences"] = JsonSerializer.SerializeToNode(names.ToDictionary(p => $"{p}/{p}.csproj", p => $"{p}/obj/$(Configuration)/net10.0/ref/{p}.dll"))
                };
                projects[W0] = Binding();
                projects[W1] = Binding("P0");
                consumer = mode switch { "missing" => Binding(), "transitive" or "unused" => Binding("P0", "P1"), _ => Binding("P1") };
            }
            if (mode != "transitive")
                consumer["documents"] = JsonSerializer.SerializeToNode(WorkerDocs(W2, resolved ?
                    ["DropUnusedCompilerReference", "LateAnalyzerBookkeeping"] : ["DropUnusedCompilerReference"]));
            if (mode == "tool") consumer["implementationDependencies"] = new JsonArray(W1);
            projects[W2] = consumer;
            Save(config, mapping);
            WorkerSync();
        }
        Mapping("narrow");
        if (resolved)
        {
            var row = WorkerConfig();
            Check(!Directory.Exists("P0/bin") && !Directory.Exists("P1/obj"), "Sync leaked output");
            Check((int)Json(Contract)["Version"]! == 10 && (bool)row["CompilerReferencesComplete"]! &&
                row["CompilerReferences"]!.AsObject().Select(k => k.Key).SequenceEqual([W1]) &&
                row["ImplementationDependencies"]!.AsArray().Count == 0 &&
                (string)row["DependencyCopies"]!["P2/bin/Release/net10.0/P0.dll"]! == "P1/bin/Release/net10.0/P0.dll", row.ToString());
        }
        WorkerApp();
        void Edit(string value, int result, string extra = " public static int Added() => 3;")
        {
            Write(WCode, $"public class P0 {{ public static int Value() => {value};{extra} }}\n");
            WorkerRun(result, 3);
        }
        WorkerRun(1, 3);
        if (!resolved)
        {
            const string added = " public static int Added() => 2;";
            Edit("1", 1, added);
            WorkerFresh(1, 3);
            foreach (string mode in new[] { "missing", "unused" })
            {
                Mapping(mode);
                Contains(Fails(["build", "//:graph", .. WorkerFlags]), "Complete compiler references differ from SDK selection");
            }
            Mapping("tool");
            WorkerRun(1);
            Edit("1 + 0", 1, added);
            Replace(W2, drop, """<ItemGroup><ProjectReference Include="../P0/P0.csproj" /></ItemGroup>""");
            Mapping("transitive");
            WorkerRun(1);
            Edit("1", 1, added + " public static int More() => 3;");
            WorkerFresh(1);
            return;
        }
        Edit("2", 2, "");
        Edit("2", 2);
        WorkerFresh(2);
        WorkerProperty(W1, "<ProduceReferenceAssembly>false</ProduceReferenceAssembly>");
        Replace(W2, "Include=\"../P1/P1.csproj\"", "Include=\"../P1/P1.csproj\" SkipUseReferenceAssembly=\"true\"");
        Mapping("implementation");
        WorkerImplementation();
        WorkerRun(2);
        Edit("2 + 0", 2);
        Write("P1/Code.cs", "public class P1 { public static int Value() => P0.Value() + 0; }\n");
        WorkerRun(2, 3);
        WorkerFresh(2);
        Mapping("tool");
        WorkerRun(2);
        Edit("2 + 0 + 0", 2);
        WorkerGenerator();
    }

    void WorkerImplementation()
    {
        var refs = WorkerConfig()["CompilerReferences"];
        Check(JsonNode.DeepEquals(refs, new JsonObject { [W1] = "P1/bin/Release/net10.0/P1.dll" }), "Expected implementation assembly");
    }

    void WorkerGenerator()
    {
        Write("Multi/Multi.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net10.0;net10.0-windows</TargetFrameworks><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><ProjectReference Include="../Generator/Generator.csproj" ReferenceOutputAssembly="false" OutputItemType="Analyzer" /></ItemGroup></Project>""");
        Write("Multi/Code.cs", "System.Console.WriteLine(Generated.Value);");
        var refs = string.Concat(new[] { "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp" }.Select(lib =>
            $"<Reference Include=\"{lib}\" HintPath=\"$(MSBuildBinPath)/Roslyn/bincore/{lib}.dll\" Private=\"false\" />"));
        Write("Generator/Generator.csproj", $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>{refs}</ItemGroup></Project>""");
        Write("Generator/Code.cs", """using Microsoft.CodeAnalysis; [Generator] public class Generate : ISourceGenerator { public void Initialize(GeneratorInitializationContext context) {} public void Execute(GeneratorExecutionContext context) { context.AddSource("Value.g.cs", "public static class Generated { public const int Value = 1; }"); } }""");
        WorkerWrite("outer.json", new { projectDefaults = new { referenceBoundary = true, preparedRestore = true } });
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")
            msbuild_sync(name="sync",projects=["Multi/Multi.csproj"],mappings="outer.json",package_build=True,resolve_references=True)
            """ + "\n");
        WorkerSync();
        var rows = Json(Contract)["Projects"]!["Multi/Multi.csproj"]!["Configurations"]!.AsArray();
        var byFramework = rows.ToLookup(row => !string.IsNullOrEmpty((string?)row!["Properties"]!["TargetFramework"]));
        Check(byFramework[false].Single()!["ImplementationDependencies"]!.AsArray().Count == 0 &&
            byFramework[true].Count() == 2 && byFramework[true].All(row =>
                JsonNode.DeepEquals(row!["ImplementationDependencies"], new JsonArray("Generator/Generator.csproj"))), rows.ToString());
        Append(BuildFile, """
            load(":graph.generated.bzl","app_graph")
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_binary")
            app_graph(name="graph",linux_stable_paths=True)
            msbuild_graph_binary(name="multi",graph=":graph",project="Multi/Multi.csproj",framework="net10.0")
            """ + "\n");
        WorkerRun(1, 4, "multi");
        Replace("Generator/Code.cs", "Value = 1", "Value = 2");
        WorkerRun(2, 4, "multi");
    }
}
