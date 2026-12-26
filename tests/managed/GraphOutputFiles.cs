using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

public sealed class GraphOutputFiles : GraphFixture
{
    public GraphOutputFiles() : base(0) { }

    [Fact]
    public void SharedDirectoryFilesHaveExplicitOwners()
    {
        foreach (string name in new[] { "Library", "App" })
        {
            string reference = name == "App" ? """<ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>""" : "";
            Write($"{name}/{name}.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>""" + reference + "</Project>");
            Write($"{name}/Code.cs", $"public class {name} {{ public static int Value() => 1; }}");
        }
        const string target = """<Project><ItemGroup><GraphOutput Include="shared/$(AssemblyName).dll" Kind="published" /></ItemGroup><Target Name="SharedOutput" AfterTargets="Build"><Copy SourceFiles="$(TargetPath)" DestinationFiles="$(MSBuildThisFileDirectory)shared/$(AssemblyName).dll" /></Target></Project>""";
        Write("Directory.Build.targets", target);
        Write("mapping.json", new JsonObject
        {
            ["projectDefaults"] = new JsonObject
            {
                ["outputFiles"] = new JsonArray("shared/wrong-framework.dll"),
                ["evaluationItems"] = new JsonArray("GraphOutput"),
                ["frameworkOverrides"] = new JsonObject { ["net11.0"] = new JsonObject { ["outputFiles"] = new JsonArray("@(GraphOutput->WithMetadataValue('Kind', 'published'));$(AbsentOutput)") } },
                ["documents"] = new JsonObject { ["Directory.Build.targets"] = new JsonObject { ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(target))), ["targets"] = new JsonArray("SharedOutput"), ["tasks"] = new JsonArray(), ["inputs"] = new JsonArray() } }
            }
        }.ToJsonString());
        Command(Runner, Root, SelectedSdk, "App/App.csproj", "--mappings", PathOf("mapping.json"));
        Contract = JsonNode.Parse(Read("graph.generated.json"))!;
        foreach (string name in new[] { "App", "Library" })
        {
            var configuration = Contract["Projects"]![$"{name}/{name}.csproj"]!["Configurations"]![0]!;
            Assert.Equal(new[] { $"shared/{name}.dll" }, configuration["OutputFiles"]!.AsArray().Select(p => p!.GetValue<string>()));
            Assert.False(configuration["ReferenceBoundary"]!.GetValue<bool>());
        }
        void Clear() { Clean(true); RemoveDirectories("shared"); }
        byte[] Check()
        {
            Clear();
            Build("action", projects: 2);
            foreach (string name in new[] { "Library", "App" }) Assert.Equal(Bytes($"{name}/bin/Release/net11.0/{name}.dll"), Bytes($"shared/{name}.dll"));
            return Bytes("shared/Library.dll");
        }
        var baseline = Check();
        Assert.Equal(baseline, Check());
        Clear();
        using var outside = new TemporaryFolder();
        File.WriteAllText(outside.At("App.dll"), "outside");
        Directory.CreateSymbolicLink(PathOf("shared"), outside.Root);
        Assert.Contains("Symlinks are not supported", Build("action", success: false).GetValue<string>());
        Directory.Delete(PathOf("shared"));
        Assert.Equal("outside", File.ReadAllText(outside.At("App.dll")));
        Assert.Equal(baseline, Check());
        Write("Library/Code.cs", "public class Library { public static int Value() => 2; }");
        Assert.NotEqual(baseline, Check());
        Check();
        Clear();
        Write("shared/App.dll", "old output");
        Assert.Contains("requires absent declared output files", Build("action", success: false).GetValue<string>());
        Clear();
        var original = Contract.DeepClone();
        foreach (var (output, error) in new[] { ("shared/Library.dll", "Overlapping output file ownership"), ("Library/bin/Release/net11.0/foreign.dll", "Overlapping output file ownership"), ("App/Code.cs", "Output file overlaps a declared input"), ("shared/missing.dll", "Missing declared output file") })
        {
            Contract = original.DeepClone();
            Contract["Projects"]!["App/App.csproj"]!["Configurations"]![0]!["OutputFiles"] = new JsonArray(output);
            Clear();
            Assert.Contains(error, Build("action", success: false).GetValue<string>());
        }
    }
}
