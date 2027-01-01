using System.Text.Json.Nodes;

public sealed class GraphTemporaryOutputs : ToolFixture
{
    [Fact]
    public void ScratchCleanupPreservesProductsAndRejectsProtectedPaths()
    {
        string workspace = PathOf("workspace");
        Directory.CreateDirectory(workspace);
        string At(string name) => Path.Combine(workspace, name);
        void Put(string name, string text) => Write(At(name), text);
        const string scratch = "obj/Release/net11.0/temporary";
        const string original = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><Target Name="GenerateScratch" BeforeTargets="CoreCompile"><MakeDir Directories="$(IntermediateOutputPath)temporary"/><WriteLinesToFile File="$(IntermediateOutputPath)temporary/$([System.Guid]::NewGuid()).txt" Lines="temporary"/></Target></Project>""";
        Put("Library.csproj", original);
        Put("Code.cs", "public class Library { public const int Value = 7; }");
        var project = new JsonObject { ["Inputs"] = new JsonArray("Library.csproj", "Code.cs"), ["OutputDirectories"] = new JsonArray("bin/Release/net11.0", "obj/Release/net11.0") };
        var contract = new JsonObject
        {
            ["RestorePlan"] = "ProjectOnly", ["RestoreLockedMode"] = new JsonArray(), ["ExecutionEngine"] = "InProcess",
            ["Version"] = 5, ["Entry"] = "Library.csproj", ["SdkVersion"] = SdkVersion, ["Properties"] = new JsonObject { ["Configuration"] = "Release" },
            ["SharedInputs"] = new JsonArray(), ["TemporaryDirectories"] = new JsonArray(scratch), ["InputDirectories"] = new JsonArray("empty-input"),
            ["Projects"] = new JsonObject { ["Library.csproj"] = project }
        };
        JsonNode Build(string? failure = null, bool clean = true)
        {
            if (clean) RemoveDirectories(At("bin"), At("obj/Release"));
            Json("contract.json", contract);
            var result = DotnetRun([GraphRunner, "action", workspace, PathOf("contract.json"), PathOf("report.json"), "Build"]);
            result.Check(failure is null);
            if (failure is not null) { Assert.Contains(failure, result.Stderr); return JsonValue.Create(result.Stderr)!; }
            Assert.False(Path.Exists(At(scratch)));
            return ReadJson("report.json");
        }
        Assert.Equal(1, Build()["temporaryDirectoriesRemoved"]!.GetValue<int>());
        var baseline = Digest(At("bin/Release/net11.0/Library.dll"));
        contract["TemporaryDirectories"]!.AsArray().Add("obj/Release/net11.0/other-temporary");
        Assert.Equal(1, Build()["temporaryDirectoriesRemoved"]!.GetValue<int>());
        Assert.Equal(baseline, Digest(At("bin/Release/net11.0/Library.dll")));
        Json("mapping.json", new { projectDefaults = new
        {
            documents = Documents("Library.csproj", original, "GenerateScratch"),
            temporaryDirectories = new[] { "$(IntermediateOutputPath)temporary" }, inputDirectories = new[] { "empty-input" }
        } });
        Command(Runner, workspace, SelectedSdk, "Library.csproj", "--mappings", PathOf("mapping.json"));
        var generated = ReadJson(At("graph.generated.json"));
        Assert.Equal(5, generated["Version"]!.GetValue<int>());
        Assert.Equal(new[] { scratch }, generated["TemporaryDirectories"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(new[] { "empty-input" }, generated["InputDirectories"]!.AsArray().Select(p => p!.GetValue<string>()));
        File.Delete(At("graph.generated.json"));
        File.Delete(At("graph.generated.bzl"));
        foreach (string directory in new[] { "outside", "obj/Release/net11.0", "bin/Release/net11.0" })
        {
            contract["TemporaryDirectories"] = new JsonArray(directory);
            Build("strict child of an owned output");
        }
        contract["TemporaryDirectories"] = new JsonArray(scratch);
        project["OutputFiles"] = new JsonArray(scratch + "/required.txt");
        Build("overlaps an input or required product");
        project.Remove("OutputFiles");
        foreach (var (copied, producer) in new[] { (scratch + "/copy.txt", "bin/Release/net11.0/Library.dll"), ("bin/Release/net11.0/copy.txt", scratch + "/producer.txt") })
        {
            project["DependencyCopies"] = new JsonObject { [copied] = producer };
            Build("overlaps an input or required product");
        }
        project.Remove("DependencyCopies");
        project["Inputs"]!.AsArray().Add(scratch + "/input.txt");
        Put(scratch + "/input.txt", "protected");
        Build("Output directory contains a declared input", clean: false);
        project["Inputs"]!.AsArray().RemoveAt(2);
        contract["Version"] = 4;
        Build("require graph contract version 5");
        contract["Version"] = 5;
        foreach (string item in new[] { """<Scratch Include="obj/Release/net11.0/temporary/result.txt" />""", """<Scratch Include="ordinary"><DataPath>obj/Release/net11.0/temporary/result.txt</DataPath></Scratch>""" })
        {
            Put("Library.csproj", original.Replace("<Project Sdk=", "<Project InitialTargets=\"ReturnScratch\" Sdk=").Replace("</Project>", "<Target Name=\"ReturnScratch\" Returns=\"@(Scratch)\"><ItemGroup>" + item + "</ItemGroup></Target></Project>"));
            Build("Target result references a temporary directory");
        }
        if (!OperatingSystem.IsWindows())
        {
            Put("Library.csproj", original.Replace("</Project>", """<Target Name="LinkScratch" AfterTargets="Build"><RemoveDir Directories="$(IntermediateOutputPath)temporary"/><Exec Command="ln -s ../../Code.cs $(IntermediateOutputPath)temporary"/></Target></Project>"""));
            Build("Symlinks are not supported");
        }
        Put("Library.csproj", original.Replace("</Project>", """<Target Name="ModifyInput" AfterTargets="Build"><WriteLinesToFile File="Code.cs" Lines="changed" Overwrite="true"/></Target></Project>"""));
        Build("Build modified a declared input");
    }
}

public sealed class GraphDependentTemporaryOutputs : GraphFixture
{
    [Fact]
    public void ScratchCannotEnterDependencyEnumerationsAcrossFreshBuilds()
    {
        Contract["Version"] = 5;
        Contract["TemporaryDirectories"] = new JsonArray("P0/obj/Release/net11.0/temporary");
        Write("P0/P0.csproj", Read("P0/P0.csproj").Replace("</Project>", """<Target Name="Scratch" BeforeTargets="CoreCompile"><MakeDir Directories="$(IntermediateOutputPath)temporary"/><WriteLinesToFile File="$(IntermediateOutputPath)temporary/$([System.Guid]::NewGuid()).txt" Lines="scratch"/></Target></Project>"""));
        for (int cycle = 0; cycle < 2; cycle++)
        {
            Clean();
            Assert.Equal(1, Build("action")["temporaryDirectoriesRemoved"]!.GetValue<int>());
            Assert.False(Path.Exists(PathOf("P0/obj/Release/net11.0/temporary")));
        }
    }
}
