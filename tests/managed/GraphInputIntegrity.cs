using RulesMSBuild;
using RulesMSBuild.GraphBuild;

public sealed class GraphInputIntegrity : GraphFixture
{
    [Fact]
    public void BuildRejectsDeclaredInputMutation()
    {
        Write("P0/data.txt", "original");
        Contract["Projects"]!["P0/P0.csproj"]!["Inputs"]!.AsArray().Add("P0/data.txt");
        Write("P0/P0.csproj", Read("P0/P0.csproj").Replace("</Project>", """<Target Name="MutateDeclaredInput" BeforeTargets="CoreCompile"><WriteLinesToFile File="data.txt" Lines="modified" Overwrite="true" /></Target></Project>"""));
        Assert.Contains("Build modified a declared input: P0/data.txt", Build(success: false).GetValue<string>());
    }

    [Fact]
    public void OutputSymlinkCreatedAfterPlanningCannotPublishExternalBytes()
    {
        if (OperatingSystem.IsWindows()) return;
        using var outside = new TemporaryFolder();
        File.WriteAllText(outside.At("marker.txt"), "outside");
        Write("P0/P0.csproj", Read("P0/P0.csproj").Replace("</Project>", $"""<Target Name="LinkOutput" AfterTargets="Build"><Exec Command="ln -s &quot;{outside.Root}&quot; &quot;$(TargetDir)foreign&quot;" /></Target></Project>"""));
        Assert.Contains("Symlinks are not supported", Build(success: false).GetValue<string>());
        Assert.Equal("outside", File.ReadAllText(outside.At("marker.txt")));
    }

    [Fact]
    public void ProductionFingerprintAndPathHelpersPreserveTheirContracts()
    {
        var configuration = new ProjectConfiguration(new(), [], ["bin"], PublishDirectory: "bin");
        Assert.Single(configuration.ForTarget("Publish").OutputDirectories);
        foreach (var configurations in new[] { Array.Empty<ProjectConfiguration>(), new[] { configuration, configuration } })
            Assert.Throws<InvalidDataException>(() => PartitionMetadata.Configuration(new ProjectContract([], [], Configurations: configurations), "a.csproj"));

        foreach (var path in new[] { "", ".", "..", "/", "/absolute", "a/", "a//b", "a/./b", "a/../b", "../outside", "a\\b" })
            Assert.False(RelativePathComponents.IsSafeRelative(path), path);
        foreach (var path in new[] { "a", "a/b", "a/.hidden", "a/..name" })
            Assert.True(RelativePathComponents.IsSafeRelative(path), path);
        foreach (var path in new[] { "C:outside", "C:/outside", "a/file:stream", "a/NUL", "con.txt", "COM1.log", "lpt9", "COM\u00b9", "LPT\u00b2.txt", "COM\u00b3.log", "NUL .txt", "CONIN$", "CONOUT$", "a/dot.", "a/space ", "a/.. /b", "a/has?wildcard", "a/has*wildcard", "a/has<angle", "a/has|pipe", "a/has\"quote", "a/control\u0001" })
            Assert.False(RelativePathComponents.IsSafeRelative(path, windows: true), path);
        foreach (var path in new[] { "a", "a/b", "a/.hidden", "a/..name", "COM0", "COM10", "NUL-more", "auxiliary.cs" })
            Assert.True(RelativePathComponents.IsSafeRelative(path, windows: true), path);
        foreach (var path in new[] { "...", "a/dot./b", "a/space ", "a/file:stream", "NUL.txt" })
            Assert.True(RelativePathComponents.IsSafeRelative(path, windows: false), path);
        var logicalRoot = PathOf("logical-relative-root");
        var physicalChild = Path.Combine(logicalRoot, "dir", "child.cs");
        Assert.Equal("dir/child.cs", RelativePathComponents.LogicalRelative(logicalRoot, physicalChild));
        var files = new ContractFiles(logicalRoot, logicalRoot + "-sdk");
        Assert.Equal(physicalChild, files.Resolve("dir/child.cs"));
        Assert.Equal(physicalChild, files.ResolveInputs(["dir/child.cs"])["dir/child.cs"]);
        FingerprintPreservesJsonBoundariesAndSinglePassEnumeration();
        BatchResolutionRechecksLinksAndTreeDigestTracksBytesAndModes();
    }

    private static void FingerprintPreservesJsonBoundariesAndSinglePassEnumeration()
    {
        foreach (var records in new[] {
            Array.Empty<string>(), new[] { "", "a", "", "b" },
            new[] { "quote\"", "backslash\\", "\n\r\t\0", "<>&+", "café", "中文", "🙂", "\uD800", null! },
            new[] { new string('x', 255) + "é", new string('y', 8192), new string('z', 100000) },
            Enumerable.Range(0, 10000).Select(i => "record:" + i).ToArray() })
        {
            var expected = TextHash(Serialize(records));
            Assert.Equal(expected, ContractFiles.Hash(records));
            var enumerations = 0;
            IEnumerable<string> SinglePass()
            {
                Assert.Equal(1, ++enumerations);
                foreach (var record in records) yield return record;
            }
            Assert.Equal(expected, ContractFiles.Hash(SinglePass()));
        }
        Assert.NotEqual(ContractFiles.Hash(["ab", "c"]), ContractFiles.Hash(["a", "bc"]));
        Assert.NotEqual(ContractFiles.Hash(["a", "b"]), ContractFiles.Hash(["b", "a"]));
    }

    private void BatchResolutionRechecksLinksAndTreeDigestTracksBytesAndModes()
    {
        var root = PathOf("paths");
        Write("paths/directory/a", "first");
        Write("paths/directory/b", "second");
        var files = new ContractFiles(root, root);
        string[] paths = ["directory/a", "directory/b"];
        var batch = files.ResolveInputs(paths);
        Assert.All(paths, path => Assert.Equal(files.Resolve(path), batch[path]));
        var a = batch[paths[0]];
        var stamp = File.GetLastWriteTimeUtc(a);
        string CheckedDigest()
        {
            var serial = ContractFiles.TreeDigest(root);
            foreach (var parallelism in new[] { 2, 4 })
                Assert.Equal(serial, ContractFiles.TreeDigest(root, parallelism));
            return serial;
        }
        var original = CheckedDigest();
        File.WriteAllText(a, "other");
        File.SetLastWriteTimeUtc(a, stamp);
        Assert.NotEqual(original, CheckedDigest());
        if (!OperatingSystem.IsWindows())
        {
            original = CheckedDigest();
            File.SetUnixFileMode(a, File.GetUnixFileMode(a) ^ UnixFileMode.UserExecute);
            Assert.NotEqual(original, CheckedDigest());
            Directory.Move(PathOf("paths/directory"), PathOf("outside"));
            Directory.CreateSymbolicLink(PathOf("paths/directory"), PathOf("outside"));
            Assert.Throws<InvalidDataException>(() => files.ResolveInputs(paths));
        }
        foreach (var invalid in new[] { "../outside/a", "/absolute", "directory//a", "directory/./a" })
            Assert.Throws<InvalidDataException>(() => files.ResolveInputs([invalid]));
    }
}
