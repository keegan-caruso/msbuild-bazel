using RulesMSBuild.BuildLauncher;

public sealed class LauncherStaging : ToolFixture
{
    [Fact]
    public void StagesTreesAndEmptyCompilerInputsWithoutOverwritingFiles()
    {
        Write("input/sub dir/app.cs", "source");
        Staging.Input(PathOf("input"), Root, "workspace/tree");
        Staging.Input("", Root, "workspace/empty.cs");
        Assert.Throws<InvalidDataException>(() => Staging.Input("", Root, "workspace/tree/sub dir/app.cs"));
        Assert.Equal("source", Read("workspace/tree/sub dir/app.cs"));
        Assert.Empty(Read("workspace/empty.cs"));
    }

    [Fact]
    public void RejectsEscapingDestinationsAndUnrelatedRuntimeFiles()
    {
        Assert.Throws<InvalidDataException>(() => Staging.Input("", PathOf("workspace"), "../escape"));
        Write("manifest", $"{PathOf("sdk")}\n{PathOf("output")}\n{PathOf("sdk-extra")}/dotnet\n");
        Assert.Throws<InvalidDataException>(() => Staging.Runtime(PathOf("manifest")));
        Assert.False(File.Exists(PathOf("escape")));
    }

    [Fact]
    public void MetadataRequiresExactIndexAndTreeMembership()
    {
        Write("tree/app.deps.json", "{}");
        Write("index", "[]\n");
        Write("app.dll", "app");
        int Copy(string expected) => Staging.Metadata(PathOf("tree"), PathOf("index"), expected,
            PathOf("app.dll"), PathOf("out"), ["app.deps.json"]);

        Assert.Throws<InvalidDataException>(() => Copy("[1]"));
        Assert.Equal(0, Copy("[]"));
        Assert.Equal("app", Read("out/app.dll"));
        Assert.Equal("{}", Read("out/app.deps.json"));
        Write("tree/extra", "");
        Assert.Throws<InvalidDataException>(() => Copy("[]"));
    }

    [Fact]
    public void CopiesOnlyProjectsWithAnEntryAssembly()
    {
        Write("project/app.dll", "main");
        Assert.Throws<InvalidDataException>(() => Staging.CopyProject(PathOf("project"), PathOf("out"), "missing.dll"));
        Assert.Equal(0, Staging.CopyProject(PathOf("project"), PathOf("out"), "app.dll"));
        Assert.Equal("main", Read("out/app.dll"));
    }
}
