using System.Text.Json;
using System.Text.Json.Nodes;
using RulesMSBuild;

public sealed class GraphManagedInputs : RawGraphFixture
{
    [Fact]
    public void ManagedEditsMatchRawGraphAndRestoreExactly()
    {
        string[] projects = ["P0", "P1", "App", "Unrelated"];
        foreach (string name in projects)
        {
            string output = name == "App" ? "<OutputType>Exe</OutputType>" : "";
            string items = name switch
            {
                "App" => """<ItemGroup><ProjectReference Include="../P0/P0.csproj"/><ProjectReference Include="../P1/P1.csproj"/></ItemGroup>""",
                "P0" or "P1" => """<ItemGroup><Compile Include="../Shared/Code.cs"/></ItemGroup>""",
                _ => ""
            };
            if (name == "P0") items += """<Import Project="Options.props"/><Import Project="Generate.targets"/>""";
            Write($"{name}/{name}.csproj", $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>{output}</PropertyGroup>{items}</Project>""");
        }
        Write("P0/Generate.targets", """<Project><Target Name="Generate" BeforeTargets="CoreCompile"><WriteLinesToFile File="$(IntermediateOutputPath)Generated.cs" Lines="internal static class Generated { internal static string Value =&gt; &quot;$([System.IO.File]::ReadAllText('$(MSBuildProjectDirectory)/meta.txt'))/$(QualificationValue)&quot;%3B }" Overwrite="true" WriteOnlyWhenDifferent="true"/><ItemGroup><Compile Include="$(IntermediateOutputPath)Generated.cs"/></ItemGroup></Target></Project>""");
        Write("Directory.Build.props", """<Project><PropertyGroup><DisableTransitiveProjectReferences>true</DisableTransitiveProjectReferences></PropertyGroup></Project>""");
        Write("NuGet.Config", """<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>""");
        Write("Shared/Code.cs", """internal static class Shared { internal static string Value => "shared-one"; }""");
        Write("P0/Resource.resx", """<root><resheader name="resmimetype"><value>text/microsoft-resx</value></resheader><resheader name="version"><value>2.0</value></resheader><data name="Value" xml:space="preserve"><value>resource-one</value></data></root>""");
        Write("P0/meta.txt", """metadata-one""");
        Write("P0/Options.props", """<Project><PropertyGroup><QualificationValue>property-one</QualificationValue></PropertyGroup></Project>""");
        Write("P0/Code.cs", """public static class P0 { public static string Value() => Shared.Value + "/" + new System.Resources.ResourceManager("P0.Resource",typeof(P0).Assembly).GetString("Value") + "/" + Generated.Value; }""");
        Write("P1/Code.cs", """public static class P1 { public static string Value() => Shared.Value; }""");
        Write("App/Code.cs", """System.Console.WriteLine(P0.Value() + ";" + P1.Value());""");
        Write("Unrelated/Code.cs", """public class Unrelated { }""");
        var review = new { sha256 = FileDigests.Sha256Lower(PathOf("P0/Generate.targets")), targets = new[] { "Generate" }, tasks = Array.Empty<string>(), inputs = new[] { "P0/meta.txt" } };
        var documents = new Dictionary<string, object> { ["P0/Generate.targets"] = review };
        using var scratch = new TemporaryFolder();
        File.WriteAllText(scratch.At("mapping.json"), JsonSerializer.Serialize(new { projectDefaults = new { referenceBoundary = true, documents } }));
        string[] entries = ["App/App.csproj", "Unrelated/Unrelated.csproj"];
        void Generate() => Command(Runner, Root, SelectedSdk, entries[0], entries[1], "--mappings", scratch.At("mapping.json"));
        Generate();
        using var raw = new TemporaryFolder();
        foreach (string file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            string destination = raw.At(Path.GetRelativePath(Root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        foreach (string entry in entries)
            Command("restore", raw.At(entry), "--configfile", raw.At("NuGet.Config"), "-p:NuGetAudit=false");
        using var driver = new TemporaryFolder();
        using var reader = new TemporaryFolder();
        string rawDriver = RawDriver(driver);
        string logReader = Assemble(reader, "tests/runtime/RawTimingLog.cs.txt", "tests/runtime/Inventory.csproj.txt");
        SortedDictionary<string, string> Products(string workspace)
        {
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (string project in projects)
                foreach (string tree in new[] { "bin/Release", "obj/Release" })
                    foreach (string file in Directory.EnumerateFiles(Path.Combine(workspace, project, tree), "*", SearchOption.AllDirectories))
                        if (Path.GetExtension(file) is ".dll" or ".pdb" or ".resources")
                            result[Path.GetRelativePath(workspace, file).Replace('\\', '/')] = FileDigests.Sha256Lower(file);
            return result;
        }
        string[] action = [GraphRunner, "action", Root, PathOf(Manifest), scratch.At("report.json")];
        SortedDictionary<string, string> Build(string label, int compilers, string expected)
        {
            ClearProducts(projects);
            Command(action);
            Assert.Equal(4, JsonNode.Parse(File.ReadAllText(scratch.At("report.json")))!["evaluatedProjects"]!.GetValue<int>());
            Assert.Equal(expected, Command(PathOf("App/bin/Release/net11.0/App.dll")));
            string log = scratch.At(label + ".binlog");
            Command(rawDriver, raw.Root, PathOf(Manifest), "build", log);
            var compiled = JsonNode.Parse(Command(logReader, log))!["compiled"]!.AsArray();
            Assert.True(compiled.Count == compilers, $"{label}: {compiled}");
            var actual = Products(Root);
            Assert.Equal(Products(raw.Root), actual);
            return actual;
        }

        const string value = "shared-one/resource-one/metadata-one/property-one;shared-one";
        var baseline = Build("seed", 4, value);
        Assert.Equal(baseline, Build("rebuild", 0, value));
        foreach (var (label, path, before, after, compilers) in new[] {
            ("shared-source", "Shared/Code.cs", "shared-one", "shared-two", 2),
            ("resource", "P0/Resource.resx", "resource-one", "resource-two", 1),
            ("generated-metadata", "P0/meta.txt", "metadata-one", "metadata-two", 1),
            ("imported-property", "P0/Options.props", "property-one", "property-two", 1) })
        {
            string original = Read(path);
            Assert.Equal(2, original.Split(before).Length);
            void Update(string text)
            {
                Write(path, text);
                File.WriteAllText(raw.At(path), text);
            }
            Update(original.Replace(before, after));
            if (label == "imported-property")
            {
                var rejected = Run(Dotnet, action);
                Assert.NotEqual(0, rejected.Code);
                Assert.Contains("Graph definition changed; rerun sync: P0/Options.props", rejected.Stderr);
                Generate();
            }
            var changed = Build(label, compilers, value.Replace(before, after));
            foreach (string file in new[] { "Unrelated/bin/Release/net11.0/Unrelated.dll", "App/bin/Release/net11.0/App.dll", "P0/obj/Release/net11.0/ref/P0.dll" })
                Assert.Equal(baseline[file], changed[file]);
            Update(original);
            if (label == "imported-property") Generate();
            Assert.Equal(baseline, Build(label + "-restored", compilers, value));
        }
    }
}
