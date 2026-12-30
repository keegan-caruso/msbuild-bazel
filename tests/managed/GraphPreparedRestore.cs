using System.Text.Json.Nodes;

public sealed class GraphPreparedRestore : GraphFixture
{
    [Fact]
    public void PreparedRestoreVerifiesAllInputsAndPayloadsBeforePublishing()
    {
        Contract["Properties"]!["DisableTransitiveProjectReferences"] = "true";
        var outputs = Directory.EnumerateDirectories(Root, "P*").SelectMany(p => Directory.EnumerateFiles(Path.Combine(p, "obj"))).Select(p => Path.GetRelativePath(Root, p).Replace('\\', '/')).ToList();
        for (int i = 0; i < 3; i++)
        {
            var declaration = Contract["Projects"]![$"P{i}/P{i}.csproj"]!;
            declaration["Inputs"] = new JsonArray(declaration["Inputs"]!.AsArray().Select(p => p!.GetValue<string>()).Where(p => !p.Contains("/obj/", StringComparison.Ordinal)).Select(p => (JsonNode?)JsonValue.Create(p)).ToArray());
            declaration["ReferenceBoundary"] = true;
            var copies = new JsonObject();
            for (int d = 0; d < i; d++)
                foreach (string extension in new[] { "dll", "pdb" }) copies[$"P{i}/bin/Release/net11.0/P{d}.{extension}"] = $"P{d}/bin/Release/net11.0/P{d}.{extension}";
            declaration["DependencyCopies"] = copies;
            Directory.Delete(PathOf($"P{i}/obj"), true);
        }
        Write("P2/P2.csproj", Read("P2/P2.csproj").Replace("</Project>", """<Target Name="PrepareExtra" BeforeTargets="Restore"><ReadLinesFromFile File="data.txt"><Output TaskParameter="Lines" ItemName="_Data" /></ReadLinesFromFile><WriteLinesToFile File="obj/restore.extra.txt" Lines="@(_Data)" Overwrite="true" /></Target></Project>"""));
        Write("P2/data.txt", "custom restore input");
        Contract["Projects"]!["P2/P2.csproj"]!["Inputs"]!.AsArray().Add("P2/data.txt");
        Contract["Projects"]!["P2/P2.csproj"]!["Inputs"]!.AsArray().Add("P2/obj/restore.extra.txt");
        outputs.Add("P2/obj/restore.extra.txt");
        Contract["Restore"] = new JsonObject
        {
            ["Inputs"] = new JsonArray(new[] { "Directory.Build.props", "P2/data.txt" }.Concat(Contract["Projects"]!.AsObject().Select(p => p.Key)).Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
            ["Outputs"] = new JsonArray(outputs.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray())
        };
        Write("contract.json", Contract.ToJsonString());
        using var artifacts = new TemporaryFolder();
        string prepared = artifacts.At("prepared");
        if (!OperatingSystem.IsWindows())
        {
            string invalid = artifacts.At("invalid");
            CopyTree(Root, invalid);
            string project = Path.Combine(invalid, "P2/P2.csproj");
            File.WriteAllText(project, File.ReadAllText(project).Replace("</Target>", """<Exec Command="chmod 1755 obj/restore.extra.txt" /></Target>"""));
            var failure = Run(Dotnet, [GraphRunner, "prepare", invalid, PathOf("contract.json"), PathOf("report.json"), prepared]);
            Assert.NotEqual(0, failure.Code);
            Assert.Contains("Invalid prepared Restore file mode", failure.Stderr);
            Assert.False(Path.Exists(prepared));
        }
        Command(GraphRunner, "prepare", Root, PathOf("contract.json"), PathOf("report.json"), prepared);
        Assert.True(File.Exists(Path.Combine(prepared, "manifest.json")));
        Assert.Equal(Read("P2/data.txt"), File.ReadAllText(Path.Combine(prepared, "P2/obj/restore.extra.txt")).Trim());
        if (!OperatingSystem.IsWindows())
            foreach (string file in Directory.EnumerateFiles(prepared, "*", SearchOption.AllDirectories)) File.SetUnixFileMode(file, (UnixFileMode)Convert.ToInt32("555", 8));
        Dictionary<string, string?> environment = new() { ["RULES_MSBUILD_GRAPH_PREPARED_RESTORE"] = prepared };
        void Check(string? failure = null)
        {
            Clean();
            var result = Build("action", env: environment, success: failure is null);
            if (failure is null) Assert.True(result["preparedRestore"]!.GetValue<bool>());
            else Assert.Contains(failure, result.GetValue<string>());
        }
        Check();
        Write("P0/Code.cs", "public class P0 { public static int Value() => 2; }");
        Check();
        foreach (string output in outputs) File.Delete(PathOf(output));
        Check();
        Execute(2);
        Write("P2/data.txt", "changed custom input");
        Check("Prepared Restore inputs changed");
        Write("P2/data.txt", "custom restore input");
        Write(".package-source/changed.nupkg", "changed package");
        Check("Prepared Restore inputs changed");
        File.Delete(PathOf(".package-source/changed.nupkg"));
        Contract["Properties"]!["Configuration"] = "Debug";
        Check("Prepared Restore inputs changed");
        Contract["Properties"]!["Configuration"] = "Release";
        environment["RESTORE_CONTRACT_TEST"] = "different environment";
        Check();
        environment.Remove("RESTORE_CONTRACT_TEST");
        string payload = Path.Combine(prepared, "P0/obj/project.assets.json");
        byte[] original = File.ReadAllBytes(payload);
        Writable(payload);
        File.WriteAllText(payload, "corrupt");
        Check("Invalid prepared Restore file");
        File.WriteAllBytes(payload, original);
        string manifest = Path.Combine(prepared, "manifest.json");
        string originalManifest = File.ReadAllText(manifest);
        var records = JsonNode.Parse(originalManifest)!;
        string valid = outputs[0];
        foreach (string output in outputs) File.Delete(PathOf(output));
        void Reject(JsonNode changed, string failure)
        {
            var files = new JsonObject { [valid] = records["Files"]![valid]!.DeepClone() };
            foreach (var (path, record) in changed["Files"]!.AsObject())
                if (path != valid) files[path] = record!.DeepClone();
            changed["Files"] = files;
            Writable(manifest);
            File.WriteAllText(manifest, changed.ToJsonString());
            File.Delete(PathOf("report.json"));
            Check(failure);
            Assert.False(File.Exists(PathOf("report.json")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Root, ".restore-*"));
            Assert.All(outputs, output => Assert.False(Path.Exists(PathOf(output)), output));
        }
        JsonNode Fresh() => JsonNode.Parse(originalManifest)!;
        var changed = Fresh();
        string mode = Path.Combine(prepared, ".nuget/invalid/mode");
        Directory.CreateDirectory(Path.GetDirectoryName(mode)!);
        File.WriteAllBytes(mode, File.ReadAllBytes(Path.Combine(prepared, valid)));
        changed["Files"]![".nuget/invalid/mode"] = records["Files"]![valid]!.DeepClone();
        changed["Files"]![".nuget/invalid/mode"]!["Mode"] = 0x1000;
        Reject(changed, "Invalid prepared Restore file");
        File.Delete(mode);
        changed = Fresh();
        changed["Files"]!["../escape"] = records["Files"]![valid]!.DeepClone();
        Reject(changed, "Expected a workspace-relative path");
        changed = Fresh();
        changed["Files"]!["undeclared.txt"] = records["Files"]![valid]!.DeepClone();
        File.WriteAllBytes(Path.Combine(prepared, "undeclared.txt"), File.ReadAllBytes(Path.Combine(prepared, valid)));
        Reject(changed, "Invalid prepared Restore file");
        File.Delete(Path.Combine(prepared, "undeclared.txt"));
        changed = Fresh();
        changed["Files"]!.AsObject().Remove(outputs[^1]);
        Reject(changed, "Prepared Restore is missing a declared output");
        string last = Path.Combine(prepared, outputs[^1]);
        byte[] lastBytes = File.ReadAllBytes(last);
        var stamp = File.GetLastWriteTimeUtc(last);
        Writable(last);
        byte[] corrupt = (byte[])lastBytes.Clone();
        corrupt[0] ^= 1;
        File.WriteAllBytes(last, corrupt);
        File.SetLastWriteTimeUtc(last, stamp);
        Reject(Fresh(), "Invalid prepared Restore file");
        File.WriteAllBytes(last, lastBytes);
        Write(valid, "conflicting output");
        File.WriteAllText(manifest, originalManifest);
        Check("Prepared Restore conflicts with existing workspace file");
        File.Delete(PathOf(valid));
        if (!OperatingSystem.IsWindows())
        {
            string link = Path.Combine(prepared, ".nuget/link/payload");
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            File.CreateSymbolicLink(link, Path.Combine(prepared, valid));
            changed = Fresh();
            changed["Files"]![".nuget/link/payload"] = records["Files"]![valid]!.DeepClone();
            Reject(changed, "Symlinks are not supported");
            File.Delete(link);
        }
        File.WriteAllText(manifest, originalManifest);
        Check();
        Clean(restore: true);
        var previous = Root + Path.DirectorySeparatorChar;
        RenameRoot("-second");
        var second = artifacts.At("second");
        Command(GraphRunner, "prepare", Root, PathOf("contract.json"), PathOf("report.json"), second);
        foreach (var file in Directory.EnumerateFiles(prepared, "*", SearchOption.AllDirectories))
            Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(second, Path.GetRelativePath(prepared, file))));
        Clean(restore: true);
        Check();
        Execute(2);
        foreach (string output in outputs)
        {
            Assert.DoesNotContain(previous, File.ReadAllText(Path.Combine(prepared, output)));
            Assert.DoesNotContain(previous, Read(output));
        }
        Assert.Contains("__RULES_MSBUILD_WORKSPACE__", File.ReadAllText(payload));
        Assert.Contains("P0.csproj", Read("P0/obj/project.assets.json"));
        Contract["Restore"]!["Inputs"]!.AsArray().RemoveAt(0);
        Check("Restore inputs must include every project, definition and shared input");
    }

    [Fact]
    public void PreparedPackagesRecheckLinksModesBytesAndNewFiles()
    {
        if (OperatingSystem.IsWindows()) return;
        using var artifacts = new TemporaryFolder();
        var outputs = Directory.GetFiles(PathOf("P0/obj")).Select(file => "P0/obj/" + Path.GetFileName(file)).ToArray();
        Clean(restore: true);
        const string payload = ".nuget/testing/1.0.0/lib/payload.txt";
        const string metadata = ".nuget/testing/1.0.0/.nupkg.metadata";
        Write("P0/P0.csproj", Read("P0/P0.csproj").Replace("</Project>", $$"""
            <Target Name="PreparePackage" BeforeTargets="Restore">
              <MakeDir Directories="../.nuget/testing/1.0.0/lib" />
              <WriteLinesToFile File="../{{payload}}" Lines="original" Overwrite="true" />
              <WriteLinesToFile File="../{{metadata}}" Lines="$(MSBuildProjectDirectory)" Overwrite="true" />
            </Target>
            <Target Name="Probe" AfterTargets="Build">
              <Exec Command="cd ../.nuget/testing/1.0.0/lib &amp;&amp; $(ProbeCommand)" Condition="'$(ProbeCommand)' != ''" />
            </Target></Project>
            """));
        var declaration = Contract["Projects"]!["P0/P0.csproj"]!;
        declaration["Inputs"] = new JsonArray("P0/P0.csproj", "P0/Code.cs");
        Contract["Projects"] = new JsonObject { ["P0/P0.csproj"] = declaration.DeepClone() };
        Contract["Entry"] = "P0/P0.csproj";
        Contract["Restore"] = new JsonObject
        {
            ["Inputs"] = new JsonArray("Directory.Build.props", "P0/P0.csproj"),
            ["Outputs"] = new JsonArray(outputs.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray())
        };
        var contract = artifacts.At("contract.json");
        var prepared = artifacts.At("prepared");
        var source = Path.Combine(prepared, payload);
        File.WriteAllText(contract, Contract.ToJsonString());
        Command(GraphRunner, "prepare", Root, contract, artifacts.At("prepare.json"), prepared);
        Assert.Contains("__RULES_MSBUILD_WORKSPACE__", File.ReadAllText(Path.Combine(prepared, metadata)));
        Clean(restore: true);
        RenameRoot("-consumer");
        var mode = File.GetUnixFileMode(source);
        Assert.Equal((UnixFileMode)0, mode & (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
        void Check(string command, string? error)
        {
            Clean(restore: true);
            RemoveDirectories(".nuget");
            var env = new Dictionary<string, string?> { ["RULES_MSBUILD_GRAPH_PREPARED_RESTORE"] = prepared, ["ProbeCommand"] = command };
            var result = Build("action", env, success: error is null, projects: 1);
            if (error is not null) Assert.Contains(error, result.GetValue<string>());
            else
            {
                Assert.True(result["readOnlyPreparedPackages"]!.GetValue<bool>());
                Assert.Equal(source, new FileInfo(PathOf(payload)).LinkTarget);
                Assert.Equal(PathOf("P0"), Read(metadata).Trim());
            }
        }
        Check("", null);
        Check("touch unexpected", "Build modified prepared packages");
        Check("cp payload.txt replacement; mv -f replacement payload.txt", "Sandbox input link changed");
        Check("chmod u+w payload.txt", "Build modified a declared input");
        File.SetUnixFileMode(source, mode);
        Check("chmod u+w payload.txt; echo modified > payload.txt; chmod 444 payload.txt", "Build modified a declared input");
    }

    private static void Writable(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (string folder in Directory.EnumerateDirectories(source)) CopyTree(folder, Path.Combine(destination, Path.GetFileName(folder)));
    }
}
