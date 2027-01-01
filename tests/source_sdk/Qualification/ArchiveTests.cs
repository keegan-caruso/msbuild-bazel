using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

internal sealed partial class Qualification
{
    private static void TestArchives(string root)
    {
        var project = Combine(root, "sdk.proj");
        File.WriteAllText(project, """
            <Project><ItemGroup Condition="source-only">
              <RepositoryReference Include="runtime" Condition="arm64">
                <BuildReference Condition="stage-two">false</BuildReference>
              </RepositoryReference>
              <RepositoryReference Remove="shared" />
              <RepositoryReference Update="compiler" BuildReference="false" />
            </ItemGroup></Project>
            """);
        var rows = JsonSerializer.SerializeToNode(References(project))!;
        Require(rows[0]!["conditions"]!.Deserialize<string[]>()!.SequenceEqual(["source-only", "arm64"]) &&
            (string?)rows[0]!["metadata"]![0]!["attributes"]!["Condition"] == "stage-two" &&
            (string?)rows[0]!["metadata"]![0]!["value"] == "false" && (string?)rows[1]!["attributes"]!["Remove"] == "shared" &&
            (string?)rows[2]!["attributes"]!["BuildReference"] == "false", "Lost conditional reference");
        File.WriteAllText(Combine(root, "global.json"), "modified");
        Reject(() => Definitions(new([root, project])), "Pinned definition changed global.json");

        string first = Combine(root, "first.tar.gz"), second = Combine(root, "second.tar.gz"), report = Combine(root, "diff.json");
        FixtureArchive(first, ("./a.dll", "before"), ("b", ""), ("c", "old"));
        FixtureArchive(second, ("b", ""), ("a.dll", "after"), ("d", "new"));
        Compare(new([first, second, report]));
        var diff = Read(report);
        Require((int)diff["unchangedFiles"]! == 1 && (int)diff["changedExtensions"]![".dll"]! == 1 &&
            (string?)diff["added"]![0] == "d" && (string?)diff["removed"]![0] == "c", "Payload comparison");
        FixtureArchive(second, ("a", "1"), ("./a", "2"));
        Reject(() => Payloads(second), "Duplicate");

        string core = Combine(root, "FSharp.Core.nupkg");
        using (var package = ZipFile.Open(core, ZipArchiveMode.Create))
            foreach (string framework in new[] { "netstandard2.0", "netstandard2.1", "net11.0" })
            {
                using var satellite = package.CreateEntry($"lib/{framework}/fr/FSharp.Core.resources.dll").Open();
                satellite.Write("MZ"u8);
            }
        CheckFSharpCore(core);
        using (var package = ZipFile.Open(core, ZipArchiveMode.Update))
            package.GetEntry("lib/netstandard2.1/fr/FSharp.Core.resources.dll")!.Delete();
        Reject(() => CheckFSharpCore(core), "netstandard2.1");
        using (var package = ZipFile.Open(core, ZipArchiveMode.Update))
            package.GetEntry("lib/net11.0/fr/FSharp.Core.resources.dll")!.Delete();
        Reject(() => CheckFSharpCore(core), "net11.0");

        TestAcquisition(Combine(root, "acquisition"));
        foreach (var mode in new[] { "restore", "corrupt", "existing", "missing-props", "missing-package" })
        {
            var source = Combine(root, mode);
            var output = Combine(source, BootstrapPath);
            var raw = Combine(GetDirectoryName(output)!, "raw.tar.gz");
            FixtureArchive(raw, (mode == "missing-props" ? "other" : "PackageVersions.props", "<Project />"));
            var pin = new Pin("https://fixture.invalid/raw.tar.gz", Digest(raw), new FileInfo(raw).Length);
            foreach (var path in new[] { "eng/bootstrap/buildBootstrapPreviouslySB.csproj", "src/sdk/NuGet.config" })
            {
                Directory.CreateDirectory(GetDirectoryName(Combine(source, path))!);
                File.WriteAllText(Combine(source, path), path);
            }
            int calls = 0;
            Result Restore(ProcessStartInfo start)
            {
                calls++;
                Require(start.WorkingDirectory == source && start.FileName == Combine(source, ".dotnet/dotnet") &&
                    start.ArgumentList[0] == "restore" && start.ArgumentList.Contains("/p:PortableTargetRid=linux-x64") &&
                    start.ArgumentList.Contains("/p:ArchiveDir=" + GetDirectoryName(raw) + "/"), "Restore handoff");
                var stage = Combine(source, "artifacts/prep-bootstrap");
                Require(File.ReadAllText(Combine(stage, "PackageVersions.props")) == "<Project />" &&
                    File.ReadAllText(Combine(stage, "buildBootstrapPreviouslySB.csproj")) == "eng/bootstrap/buildBootstrapPreviouslySB.csproj" &&
                    File.ReadAllText(Combine(stage, "NuGet.config")) == "src/sdk/NuGet.config", "Staged bootstrap input");
                if (mode == "missing-package") FixtureArchive(output, ("PackageVersions.props", "props"));
                else FixtureArchive(output, ("PackageVersions.props", "props"), ("a.nupkg", "package"));
                return new(0, "");
            }
            var suite = new Qualification { simulate = Restore };
            object Prepare() => suite.RestoreBootstrap(source, pin);
            if (mode == "corrupt")
            {
                File.WriteAllText(raw, "corrupt");
                Reject(() => Prepare(), "identity mismatch");
                Require(!Directory.Exists(Combine(source, "artifacts")), "Staged corrupt archive");
            }
            else if (mode == "existing")
            {
                File.WriteAllText(output, "existing");
                Reject(() => Prepare(), "already exists");
            }
            else if (mode == "missing-props") Reject(() => Prepare(), "lacks PackageVersions");
            else if (mode == "missing-package") Reject(() => Prepare(), "lacks package inventory");
            else
            {
                var result = JsonSerializer.SerializeToNode(Prepare())!;
                Require(JsonNode.DeepEquals(result, Read(Combine(source, "artifacts/log/bootstrap-inputs.json"))) &&
                    (string?)result["rawArchiveSha256"] == pin.sha256 && result["members"]!.AsArray().Count == 2, "Bootstrap provenance");
                foreach (var member in result["members"]!.AsArray())
                {
                    var expected = (string?)member!["name"] == "a.nupkg" ? "package"u8 : "props"u8;
                    Require((string?)member["sha256"] == Convert.ToHexStringLower(SHA256.HashData(expected)), "Bootstrap member digest");
                }
            }
            Require(calls == (mode is "restore" or "missing-package" ? 1 : 0), "Unexpected Restore");
        }
    }

    private static void TestAcquisition(string root)
    {
        Directory.CreateDirectory(root);
        var original = Combine(root, "sdk.partial");
        File.WriteAllText(original, "original");
        var pins = new[] { "bootstrapSdk", "raw", "controllerSdk" }.Select(x => new Pin("https://fixture.invalid/" + x, Digest(original), 8)).ToArray();
        using var barrier = new Barrier(2);
        Result Query(ProcessStartInfo start)
        {
            Require(start.ArgumentList[0] == "--batch" && start.ArgumentList.TakeLast(3).SequenceEqual(["cquery", "//:source", "--output=files"]), "Acquisition flags");
            var output = Argument(start, "--output_base");
            var module = File.ReadAllText(Combine(start.WorkingDirectory, "MODULE.bazel"));
            Directory.CreateDirectory(Combine(output, "external"));
            foreach (var pin in pins)
            {
                Require(module.Contains(pin.url) && module.Contains(pin.sha256), "Missing pin");
                File.Copy(original, Combine(output, "external", pin.Filename()));
            }
            Require(barrier.SignalAndWait(TimeSpan.FromSeconds(10)), "Concurrent acquisition");
            return new(0, string.Join('\n', pins.Reverse().Select(x => "external/" + x.Filename())));
        }

        var suite = new Qualification { simulate = Query };
        Parallel.Invoke(() => suite.Acquire(root, pins, false), () => suite.Acquire(root, pins, false));
        Require(Directory.GetFileSystemEntries(root).Length == 4 && File.ReadAllText(original) == "original", "Temporary files or modified partial");
        var offline = new Qualification { simulate = _ => throw new InvalidOperationException("Unexpected fetch") };
        offline.Acquire(root, pins, true);
        var path = Combine(root, pins[0].Filename());
        File.WriteAllText(path, "corrupt!");
        Reject(() => offline.Acquire(root, pins, false), "identity mismatch");
        Require(File.ReadAllText(path) == "corrupt!", "Overwrote corrupted input");
        File.Delete(path);
        Reject(() => offline.Acquire(root, pins, true), "identity mismatch");
    }
}
