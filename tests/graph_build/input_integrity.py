"""Per-pass path reuse retains content, mode, symlink and post-build checks."""

import json
from pathlib import Path
import tempfile

from qualify import DOTNET, ROOT, RUNNER, fixture, run


def main():
    with tempfile.TemporaryDirectory(prefix='graph-input-integrity-') as temporary:
        work = Path(temporary).resolve()
        root = work / 'workspace'
        root.mkdir()
        contract = fixture(root)
        data = root / 'P0/data.txt'
        data.write_text('original')
        contract['Projects']['P0/P0.csproj']['Inputs'].append('P0/data.txt')
        project = root / 'P0/P0.csproj'
        project.write_text(project.read_text().replace('</Project>',
            '<Target Name="MutateDeclaredInput" BeforeTargets="CoreCompile">'
            '<WriteLinesToFile File="data.txt" Lines="modified" Overwrite="true" />'
            '</Target></Project>'))
        manifest = work / 'contract.json'
        manifest.write_text(json.dumps(contract))
        failure = run(DOTNET, RUNNER, 'build', root, manifest, work / 'report.json', success=False)
        assert 'Build modified a declared input: P0/data.txt' in failure.stderr, failure.stderr

        # The ownership plan exists before targets run. A later output symlink
        # must still fail the real artifact path check before external bytes publish.
        linked_root = work / 'linked-workspace'
        linked_root.mkdir()
        linked_contract = fixture(linked_root)
        outside = work / 'linked-outside'
        outside.mkdir()
        marker = outside / 'marker.txt'
        marker.write_text('outside')
        project = linked_root / 'P0/P0.csproj'
        project.write_text(project.read_text().replace('</Project>',
            '<Target Name="LinkOutput" AfterTargets="Build"><Exec Command="ln -s &quot;' + str(outside) +
            '&quot; &quot;$(TargetDir)foreign&quot;" /></Target></Project>'))
        linked_manifest = work / 'linked-contract.json'
        linked_manifest.write_text(json.dumps(linked_contract))
        failure = run(DOTNET, RUNNER, 'build', linked_root, linked_manifest, work / 'linked-report.json', success=False)
        assert 'Symlinks are not supported' in failure.stderr, failure.stderr
        assert marker.read_text() == 'outside'

        # Exercise the production path/digest helpers directly, without copying
        # or mutating the real SDK just to change one executable bit.
        harness = work / 'harness'
        harness.mkdir()
        (harness / 'Harness.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk">'
            f'<Import Project="{ROOT}/tools/MSBuildAdapter.props" />'
            '<PropertyGroup><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>'
            f'<ItemGroup><Compile Include="{ROOT}/tools/PreparedPackageStaging.cs" />'
            f'<Compile Include="{ROOT}/tools/GraphBuild/*.cs" '
            f'Exclude="{ROOT}/tools/GraphBuild/Program.cs" /></ItemGroup></Project>')
        (harness / 'Program.cs').write_text('''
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
foreach (var path in new[] { "", ".", "..", "/", "/absolute", "a/", "a//b", "a/./b", "a/../b", "../outside", "a\\\\b" })
{
    if (RelativePathComponents.IsSafeRelative(path)) throw new Exception("Unsafe path components accepted");
}
foreach (var path in new[] { "a", "a/b", "a/.hidden", "a/..name" })
{
    if (!RelativePathComponents.IsSafeRelative(path)) throw new Exception("Safe path components rejected");
}
foreach (var path in new[] { "C:outside", "C:/outside", "a/file:stream", "a/NUL", "con.txt", "COM1.log", "lpt9", "COM\\u00b9", "LPT\\u00b2.txt", "COM\\u00b3.log", "NUL .txt", "CONIN$", "CONOUT$", "a/dot.", "a/space ", "a/.. /b", "a/has?wildcard", "a/has*wildcard", "a/has<angle", "a/has|pipe", "a/has\\\"quote", "a/control\\u0001" })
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
    new[] { "quote\\\"", "backslash\\\\", "\\n\\r\\t\\0", "<>&+", "caf\u00e9", "\u4e2d\u6587", "\U0001f642", "\\uD800", null! },
    new[] { new string('x', 255) + "\u00e9", new string('y', 8192), new string('z', 100000) },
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
''')
        run(DOTNET, 'build', harness / 'Harness.csproj', '-c', 'Release', '--nologo', '-p:UseSharedCompilation=false')
        result = run(DOTNET, harness / 'bin/Release/net11.0/Harness.dll', work)
        print(result.stdout.strip())
        print('PASS: target input mutation and post-plan output symlink rejected before publishing those bytes')


if __name__ == '__main__':
    main()
