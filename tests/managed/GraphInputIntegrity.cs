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
        Write("harness/Harness.csproj", $"""<Project Sdk="Microsoft.NET.Sdk"><Import Project="{Repository}/tools/MSBuildAdapter.props" /><PropertyGroup><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><Compile Include="{Repository}/tools/PreparedPackageStaging.cs" /><Compile Include="{Repository}/tools/GraphBuild/*.cs" Exclude="{Repository}/tools/GraphBuild/Program.cs" /></ItemGroup></Project>""");
        Write("harness/Program.cs", """
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RulesMSBuild;
using RulesMSBuild.GraphBuild;
var configuration = new ProjectConfiguration(new(), [], ["bin"], PublishDirectory: "bin");
if (configuration.ForTarget("Publish").OutputDirectories.Length != 1)
    throw new Exception("Duplicate Publish output directory");
foreach (var configurations in new[] { Array.Empty<ProjectConfiguration>(), new[] { configuration, configuration } })
{
    try
    {
        PartitionReferences.Configuration(new ProjectContract([], [], Configurations: configurations), "a.csproj");
        throw new Exception("Ambiguous partition configuration accepted");
    }
    catch (InvalidDataException) { }
}
GraphProfile.Reset(false);
GraphProfile.RecordBytes("disabled", 1);
GraphProfile.Enabled = true;
if (JsonSerializer.Serialize(GraphProfile.Report) != "{}") throw new Exception("Disabled profiling collected data");
GraphProfile.Reset(false);
foreach (var path in new[] { "", ".", "..", "/", "/absolute", "a/", "a//b", "a/./b", "a/../b", "../outside", "a\\b" })
{
    if (RelativePathComponents.IsSafeRelative(path)) throw new Exception("Unsafe path components accepted");
}
foreach (var path in new[] { "a", "a/b", "a/.hidden", "a/..name" })
{
    if (!RelativePathComponents.IsSafeRelative(path)) throw new Exception("Safe path components rejected");
}
foreach (var path in new[] { "C:outside", "C:/outside", "a/file:stream", "a/NUL", "con.txt", "COM1.log", "lpt9", "COM\u00b9", "LPT\u00b2.txt", "COM\u00b3.log", "NUL .txt", "CONIN$", "CONOUT$", "a/dot.", "a/space ", "a/.. /b", "a/has?wildcard", "a/has*wildcard", "a/has<angle", "a/has|pipe", "a/has\"quote", "a/control\u0001" })
{
    if (RelativePathComponents.IsSafeRelative(path, windows: true)) throw new Exception("Windows path alias accepted: " + path);
}
foreach (var path in new[] { "a", "a/b", "a/.hidden", "a/..name", "COM0", "COM10", "NUL-more", "auxiliary.cs" })
{
    if (!RelativePathComponents.IsSafeRelative(path, windows: true)) throw new Exception("Safe Windows path rejected: " + path);
}
foreach (var path in new[] { "...", "a/dot./b", "a/space ", "a/file:stream", "NUL.txt" })
{
    if (!RelativePathComponents.IsSafeRelative(path, windows: false)) throw new Exception("Unix path behavior changed: " + path);
}
var logicalRoot = Path.Combine(Path.GetTempPath(), "logical-relative-root");
var physicalChild = Path.Combine(logicalRoot, "dir", "child.cs");
if (RelativePathComponents.LogicalRelative(logicalRoot, physicalChild) != "dir/child.cs")
    throw new Exception("Logical contract path has native separators");
var normalizedFiles = new ContractFiles(logicalRoot, logicalRoot + "-sdk");
if (normalizedFiles.Resolve("dir/child.cs") != physicalChild ||
    normalizedFiles.ResolveInputs(["dir/child.cs"])["dir/child.cs"] != physicalChild)
    throw new Exception("Contract resolution did not produce native absolute paths");
string LegacyHash(IEnumerable<string> records) => Convert.ToHexStringLower(
    SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(records))));
foreach (var records in new[] {
    Array.Empty<string>(), new[] { "", "a", "", "b" },
    new[] { "quote\"", "backslash\\", "\n\r\t\0", "<>&+", "café", "中文", "🙂", "\uD800", null! },
    new[] { new string('x', 255) + "é", new string('y', 8192), new string('z', 100000) },
    Enumerable.Range(0, 10000).Select(i => "record:" + i).ToArray() })
{
    if (ContractFiles.Hash(records) != LegacyHash(records)) throw new Exception("Fingerprint JSON format changed");
    var enumerations = 0;
    IEnumerable<string> SinglePass()
    {
        if (++enumerations != 1) throw new Exception("Records enumerated more than once");
        foreach (var record in records) yield return record;
    }
    if (ContractFiles.Hash(SinglePass()) != LegacyHash(records)) throw new Exception("Deferred fingerprint changed");
}
if (ContractFiles.Hash(["ab", "c"]) == ContractFiles.Hash(["a", "bc"]) ||
    ContractFiles.Hash(["a", "b"]) == ContractFiles.Hash(["b", "a"]))
    throw new Exception("Fingerprint lost record boundaries or order");
var root = Path.Combine(args[0], "paths");
Directory.CreateDirectory(Path.Combine(root, "directory"));
var a = Path.Combine(root, "directory/a");
var b = Path.Combine(root, "directory/b");
File.WriteAllText(a, "first");
File.WriteAllText(b, "second");
var files = new ContractFiles(root, root);
var paths = new[] { "directory/a", "directory/b" };
var batch = files.ResolveInputs(paths);
if (paths.Any(p => batch[p] != files.Resolve(p))) throw new Exception("Path mismatch");
var stamp = File.GetLastWriteTimeUtc(a);
string CheckedDigest()
{
    var serial = ContractFiles.TreeDigest(root);
    foreach (var parallelism in new[] { 2, 4 })
        if (ContractFiles.TreeDigest(root, parallelism) != serial) throw new Exception("Parallel tree order or digest changed");
    return serial;
}
var original = CheckedDigest();
File.WriteAllText(a, "other");
File.SetLastWriteTimeUtc(a, stamp);
if (original == CheckedDigest()) throw new Exception("Content change ignored");
if (!OperatingSystem.IsWindows())
{
    original = CheckedDigest();
    File.SetUnixFileMode(a, File.GetUnixFileMode(a) ^ UnixFileMode.UserExecute);
    if (original == CheckedDigest()) throw new Exception("SDK mode change ignored");
    Directory.Move(Path.Combine(root, "directory"), Path.Combine(args[0], "outside"));
    Directory.CreateSymbolicLink(Path.Combine(root, "directory"), Path.Combine(args[0], "outside"));
    try { files.ResolveInputs(paths); throw new Exception("New ancestor link accepted"); }
    catch (InvalidDataException) { }
}
foreach (var invalid in new[] { "../outside/a", "/absolute", "directory//a", "directory/./a" })
{
    try { files.ResolveInputs([invalid]); throw new Exception("Invalid path accepted"); }
    catch (InvalidDataException) { }
}
Console.WriteLine("PASS: fingerprint compatibility, batch paths, fresh symlink checks, timestamp-independent bytes and SDK modes");
""");
        Command("build", PathOf("harness/Harness.csproj"), "-c", "Release", "--nologo", "-p:UseSharedCompilation=false");
        Assert.Contains("PASS: fingerprint compatibility", Command(PathOf("harness/bin/Release/net11.0/Harness.dll"), Root));
    }
}
