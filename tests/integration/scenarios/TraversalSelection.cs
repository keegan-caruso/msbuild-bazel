internal sealed partial class Scenario
{
    void TraversalSelection(string sdk, string archive)
    {
        var original = new[] { TRoot, TNested, TLibrary, TCode, "mappings.json", DirectoryProps }.ToDictionary(p => p, Read);
        void Restore(params string[] paths)
        {
            foreach (string path in paths) Write(path, original[path]);
        }
        void Stale() => Contains(Fails("run", "//:sync", "--", "--check"), "stale");
        void Variant(string row, int value = 1, string property = "")
        {
            TraversalSync();
            TraversalRun(row, value);
            string fixture = $"{Scratch}/{row}-authored";
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string file in Directory.EnumerateFiles(".", "*", options))
                if (Path.GetExtension(file) is ".cs" or ".csproj" or ".proj" or ".props" or ".targets" || Path.GetFileName(file) == "global.json")
                    Copy(file, Path.Combine(fixture, file));
            var expected = TraversalBaseline(sdk, archive, fixture, $"{Scratch}/{row}-raw", property);
            Check(expected.SequenceEqual(TraversalProducts(GraphWorkspace)), "Traversal products differ for " + row);
        }
        void AddReference(string reference) => Replace(TRoot, "</ItemGroup>", $"<ProjectReference {reference}/></ItemGroup>");
        void AddProperty(string key, string value) =>
            Replace(TRoot, "<ItemGroup>", $"<PropertyGroup><{key}>{value}</{key}></PropertyGroup><ItemGroup>");

        AddReference("Include=\"src/Library/Library.csproj\"");
        Variant("duplicate");
        var contract = Json(Contract);
        var projects = contract["Projects"]!.AsObject();
        Check(projects.Count == 5, "Duplicate references must share a project");
        foreach (string path in new[] { TRoot, TNested })
        {
            Check(projects[path]!["OutputDirectories"]!.AsArray().Count == 0, path);
            var assets = Path.Combine(Path.GetDirectoryName(path)!, "obj/project.assets.json");
            Check(contract["Restore"]!["Outputs"]!.AsArray().Any(p => (string?)p == assets), assets);
        }
        Check(!Read(GraphDefs).Contains("\"dirs.proj|net45\""), "Unexpected traversal configuration");

        // Glob membership changes must invalidate sync in both directions.
        Replace(TNested, """<ProjectReference Include="Library/Library.csproj"/><ProjectReference Include="App/App.csproj"/>""",
            """<ProjectReference Include="**/*.csproj"/>""");
        TraversalSync();
        Copy(TLibrary, "src/Extra/Extra.csproj");
        Write("src/Extra/Code.cs", "public class Extra { public static int Value() => 42; }\n");
        Stale();
        Variant("wildcard-added");
        Check(File.Exists(GraphWorkspace + "/src/Extra/bin/Release/net10.0/Extra.dll"), "Missing Extra.dll");
        Delete("src/Extra");
        Stale();
        Restore(TNested, TRoot);

        Copy(TLibrary, "Optional/Optional.csproj");
        Write("Optional/Code.cs", "public class Optional {}\n");
        AddReference("Include=\"Optional/Optional.csproj\" Condition=\"'$(IncludeOptional)' == 'true'\" AdditionalProperties=\"Configuration=Debug\"");
        TraversalSync();
        Check(!Json(Contract)["Projects"]!.AsObject().ContainsKey("Optional/Optional.csproj"), "Unexpected optional project");
        WorkerWrite("mappings.json", new { projectDefaults = new { preparedRestore = true, properties = new { IncludeOptional = "true" } } });
        Variant("optional-on", property: "-p:IncludeOptional=true");
        Check(File.Exists(GraphWorkspace + "/Optional/bin/Debug/net10.0/Optional.dll") && !Path.Exists(GraphWorkspace + "/Optional/bin/Release"), "Optional configuration");

        Restore(TRoot, "mappings.json");
        AddProperty("TraversalGlobalProperties", "Flavor=Blue");
        WorkerProperty(DirectoryProps, """<DefineConstants Condition="'$(Flavor)' == 'Blue'">$(DefineConstants);BLUE</DefineConstants>""");
        Write(TCode, """
            public class Library {
                public static int Value() =>
            #if BLUE
                    7;
            #else
                    1;
            #endif
            }
            """ + "\n");
        Variant("propagated-properties", 7);
        Restore(TRoot, TCode, DirectoryProps);
        Replace(TLibrary, "<TargetFramework>net10.0</TargetFramework>", "<TargetFrameworks>net10.0;net10.0-windows</TargetFrameworks>");
        Variant("multi-target");
        Check(File.Exists(GraphWorkspace + "/src/Library/bin/Release/net10.0-windows/Library.dll"), "Missing Windows TFM");

        // Task-time selection is invisible to graph MSBuild and must fail closed.
        const string selection = "Traversal per-reference target selection requires conditional ProjectReference";
        void Reject(string diagnostic)
        {
            Contains(Fails("run", "//:sync"), diagnostic);
            Restore(TRoot);
        }
        const string tests = "Include=\"tests/Tests/Tests.csproj\"";
        foreach (var attribute in new[] { "Build=\"false\"", "Pack=\"false\"", "Publish=\"false\"", "Targets=\"Custom\"" })
        {
            Replace(TRoot, tests, tests + " " + attribute);
            Reject(selection);
        }
        AddProperty("TraversalPublishGlobalProperties", "Flavor=Blue");
        Reject(selection);
        AddProperty("TraversalSkipUnsupportedProjects", "true");
        Reject("Traversal execution-time project skipping is not supported");
        Replace(TRoot, TNested, "missing.proj");
        Reject("missing.proj");
        Write("unsupported.proj", original[TLibrary]);
        Replace(BuildFile, "projects = [\"dirs.proj\"]", "projects = [\"unsupported.proj\"]");
        Reject("Graph sync requires a supported .NET SDK project");
        Replace(BuildFile, "projects = [\"unsupported.proj\"]", "projects = [\"dirs.proj\"]");
        Delete("unsupported.proj");
        Replace("global.json", "4.1.82", "99.0.0");
        Reject("Microsoft.Build.Traversal");
        Replace("global.json", "99.0.0", "4.1.82");
        Restore(TLibrary);
        Delete("Optional");
        TraversalSync();
        TraversalRun("restored-selection");
    }
}
