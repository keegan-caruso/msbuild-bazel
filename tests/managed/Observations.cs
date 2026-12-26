using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using RulesMSBuild;
using RulesMSBuild.GraphBuild;
using RulesMSBuild.ProjectSync;

public sealed class Observations : ToolFixture
{
    private static void Check(bool value, string message) => Assert.True(value, message);

    private static bool Overlap(string left, string right) => left == right || left.StartsWith(right + "/", StringComparison.Ordinal) || right.StartsWith(left + "/", StringComparison.Ordinal);

    [Fact]
    public void LogicalRunfileParentsPreserveSeparatorsAndNativeComparisonsRespectHost()
    {
        Assert.Equal("bin/Release/net11.0", RelativePathComponents.LogicalParent("bin/Release/net11.0/Library.dll"));
        Assert.Null(RelativePathComponents.LogicalParent("Library.dll"));
        Assert.Equal(OperatingSystem.IsWindows(), RelativePathComponents.NativeComparer.Equals("Repo/App", "repo/app"));
        CppCliOutputPaths.ValidateContract("Bridge.VCXPROJ", "obj/CppCliSupport/CppClrSupport_Bridge.csproj",
            new string('a', 64), "net11.0", "win-x64", "Invalid helper: ");
    }

    [Fact]
    public void DigestEncodingsModesAndMutation()
    {
        var path = Path.GetTempFileName();
        try
        {
            foreach (var size in new[] { 0, 1, 131073 })
            {
                File.WriteAllBytes(path, Enumerable.Range(0, size).Select(i => (byte)i).ToArray());
                foreach (var mode in new[] { 384, 493, 1023 })
                {
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, (UnixFileMode)mode);
                    var observed = FileObservation.Read(path);
                    var content = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
                    var actualMode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(path);
                    Check(observed.Digest == content.ToLowerInvariant() + ":" + (actualMode & 511).ToString(CultureInfo.InvariantCulture), "qualification encoding");
                }
            }
            var before = FileObservation.Read(path);
            var timestamp = File.GetLastWriteTimeUtc(path);
            var bytes = File.ReadAllBytes(path); bytes[0] ^= 1; File.WriteAllBytes(path, bytes); File.SetLastWriteTimeUtc(path, timestamp);
            var after = FileObservation.Read(path);
            Check(before.Digest != after.Digest, "same-size/time mutation");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void OwnershipMatchesPairwisePolicy()
    {
        var random = new Random(602);
        for (var iteration = 0; iteration < 150; iteration++)
        {
            var owners = Enumerable.Range(0, 16).Select(_ => new object()).ToArray();
            var directories = owners.SelectMany(owner => Enumerable.Range(0, random.Next(3)).Select(_ => (owner, path: "tree/" + random.Next(8) + (random.Next(2) == 0 ? "/nested" : "")))).ToArray();
            var files = owners.SelectMany(owner => Enumerable.Range(0, random.Next(4)).Select(_ => (owner, path: "tree/" + random.Next(8) + (random.Next(2) == 0 ? "/nested" : "") + "/file" + random.Next(3)))).ToArray();
            var index = new OutputOwnershipIndex<object>(directories, files);
            var expected = owners.Where(owner => owners.Any(other => !ReferenceEquals(owner, other) &&
                (files.Where(p => p.owner == owner).Any(left => files.Any(right => right.owner == other && left.path == right.path)) ||
                 directories.Where(p => p.owner == owner).Any(left => files.Any(right => right.owner == other && right.path.StartsWith(left.path + "/", StringComparison.Ordinal)) || directories.Any(right => right.owner == other && Overlap(left.path, right.path))) ||
                 directories.Where(p => p.owner == other).Any(right => files.Any(left => left.owner == owner && left.path.StartsWith(right.path + "/", StringComparison.Ordinal)))))).ToHashSet();
            Check(index.ConflictingOwners().SetEquals(expected), "pairwise conflict policy");
            foreach (var path in files.Select(p => p.path).Append("tree/80/file0"))
            {
                var expectedOwners = owners.Where(owner => files.Any(p => p.owner == owner && p.path == path) || directories.Any(p => p.owner == owner && path.StartsWith(p.path + "/", StringComparison.Ordinal))).ToHashSet();
                Check(index.Owners(path).ToHashSet().SetEquals(expectedOwners), "file ownership and component boundaries");
            }
        }
        var a = new object(); var b = new object();
        var valid = new OutputOwnership<object>("/root", [(a, "/root/a"), (a, "/root/a"), (a, "/root/a/nested"), (b, "/root/ab")], [(a, "/root/a/file"), (a, "/root/a/file")], []);
        valid.Validate(); Check(valid.Owner("/root/a/nested/file") == a && valid.Owner("/root/a/file") == a && valid.Owner("/root/ab/file") == b && valid.Owner("/root/other/file") is null, "runner owner");
        void Reject((object, string)[] dirs, (object, string)[] files)
        {
            try { new OutputOwnership<object>("/root", dirs, files, []).Validate(); }
            catch (InvalidDataException) { return; }
            throw new Exception("runner accepted overlap");
        }
        Reject([(a, "/root/a"), (b, "/root/a/nested")], []);
        Reject([(a, "/root/a")], [(a, "/root/a")]);
        Reject([], [(a, "/root/a"), (b, "/root/a")]);
        Reject([(b, "/root/a/nested")], [(a, "/root/a")]);
    }

    [Fact]
    public void IndependentOwnershipScaling()
    {
        foreach (var count in new[] { 1000, 4000, 16000 })
        {
            var owners = Enumerable.Range(0, count).Select(_ => new object()).ToArray();
            var watch = Stopwatch.StartNew();
            var index = new OutputOwnershipIndex<object>(owners.Select((owner, i) => (owner, "projects/" + i + "/bin")), owners.Select((owner, i) => (owner, "projects/" + i + "/obj/ref.dll")));
            Check(index.ConflictingOwners().Count == 0, "independent conflicts");
            foreach (var (owner, i) in owners.Select((owner, i) => (owner, i))) Check(index.Owners("projects/" + i + "/bin/a.dll").Single() == owner, "independent owner");
            Console.WriteLine($"OWNERSHIP_SCALING nodes={count} elapsed_ms={watch.Elapsed.TotalMilliseconds:F2} prior_ordered_pairs={(long)count * (count - 1)}");
        }
    }

    [Fact]
    public void TreeInventoriesOrderingAndLinkRejection()
    {
        var root = Directory.CreateTempSubdirectory("no-link-tree-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "z-dir", "empty"));
            Directory.CreateDirectory(Path.Combine(root, "a-empty"));
            File.WriteAllText(Path.Combine(root, "z-dir", "inside.txt"), "inside");
            File.WriteAllText(Path.Combine(root, "b.txt"), "root");
            string Relative(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
            var entries = NoLinkTree.Entries(root, "entry: ", ordered: true).ToArray();
            Check(entries.Select(entry => Relative(entry.Path)).SequenceEqual(
                new[] { "a-empty", "b.txt", "z-dir", "z-dir/empty", "z-dir/inside.txt" }), "ordered directory inventory");
            Check(entries.Select(entry => (Relative(entry.Path), entry.IsDirectory)).SequenceEqual(
                new[] { ("a-empty", true), ("b.txt", false), ("z-dir", true), ("z-dir/empty", true), ("z-dir/inside.txt", false) }), "entry directory flags");
            Check(NoLinkTree.Files(root, "file: ").Select(Relative).ToHashSet().SetEquals(
                new[] { "b.txt", "z-dir/inside.txt" }), "file-only inventory");
            void Rejected<T>(Func<IEnumerable<T>> walk, string expected)
            {
                try { _ = walk().ToArray(); throw new Exception("Linked tree accepted"); }
                catch (InvalidDataException error) { Check(error.Message == expected, "link diagnostic changed"); }
            }
            var alias = root + "-alias";
            try
            {
                Directory.CreateSymbolicLink(alias, root);
                Rejected(() => NoLinkTree.Entries(alias, "entry: "), "entry: " + alias);
                Check(NoLinkTree.Files(alias, "file: ").Count() == 2, "file walker changed root-validation policy");
            }
            finally { Directory.Delete(alias); }
            foreach (var kind in new[] { "file", "directory", "dangling" })
            {
                var link = Path.Combine(root, "0-link");
                if (kind == "directory") Directory.CreateSymbolicLink(link, Path.Combine(root, "z-dir"));
                else File.CreateSymbolicLink(link, Path.Combine(root, kind == "file" ? "b.txt" : "missing"));
                try
                {
                    Rejected(() => NoLinkTree.Entries(root, "entry: ", ordered: true).Take(1), "entry: " + link);
                    Rejected(() => NoLinkTree.Files(root, "file: "), "file: " + link);
                }
                finally { if (kind == "directory") Directory.Delete(link); else File.Delete(link); }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine("PASS: tree membership, empty directories, ordinal depth-first order, roots and file/directory/dangling links");
    }

    [Fact]
    public void ConfiguredProjectNodeAndRequestKeys()
    {
        var engine = Path.Combine(SDK, "sdk/11.0.100");
        System.Reflection.Assembly? Resolve(System.Runtime.Loader.AssemblyLoadContext context, System.Reflection.AssemblyName name) =>
            File.Exists(Path.Combine(engine, name.Name + ".dll")) ? context.LoadFromAssemblyPath(Path.Combine(engine, name.Name + ".dll")) : null;
        var previous = Environment.GetEnvironmentVariable("MSBUILD_EXE_PATH");
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += Resolve;
        Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(engine, "MSBuild.dll"));
        var root = Directory.CreateTempSubdirectory("configured-project-").FullName;
        try
        {
            var project = Path.Combine(root, OperatingSystem.IsWindows() ? "a-b.proj" : "a|b.proj");
            File.WriteAllText(project, "<Project><Target Name=\"Build\" /></Project>");
            var graph = new Microsoft.Build.Graph.ProjectGraph(new[] {
                new Microsoft.Build.Graph.ProjectGraphEntryPoint(project, new Dictionary<string, string> { ["A"] = "x;B=y" }),
                new Microsoft.Build.Graph.ProjectGraphEntryPoint(project, new Dictionary<string, string> { ["A"] = "x", ["B"] = "y" }) });
            string Legacy(Microsoft.Build.Execution.ProjectInstance state) => state.FullPath + "|" + string.Join(";",
                state.GlobalProperties.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));
            Check(graph.ProjectNodes.Count == 2, "MSBuild collapsed distinct configurations");
            Check(graph.ProjectNodes.Select(node => Legacy(node.ProjectInstance)).Distinct().Count() == 1, "Legacy collision fixture stopped colliding");
            Check(graph.ProjectNodes.ToDictionary(node => ConfiguredProjectKey.Create(node.ProjectInstance)).Count == 2, "Configured nodes collided");
            foreach (var node in graph.ProjectNodes)
            {
                var state = node.ProjectInstance;
                var request = new Microsoft.Build.Execution.BuildRequestData(state, new[] { "Build" });
                Check(ConfiguredProjectKey.Create(state) == ConfiguredProjectKey.Create(request), "Actual node/request forms differ");
                var pathRequest = new Microsoft.Build.Execution.BuildRequestData(project, state.GlobalProperties, null, new[] { "Build" }, null);
                Check(ConfiguredProjectKey.Create(state) == ConfiguredProjectKey.Create(pathRequest), "Actual path request form differs");
                var properties = state.GlobalProperties.Reverse().ToDictionary(pair => pair.Key, pair => pair.Value);
                var reordered = new Microsoft.Build.Execution.ProjectInstance(project, properties, null);
                Check(ConfiguredProjectKey.Create(reordered) == ConfiguredProjectKey.Create(state), "Property insertion order changed identity");
            }
            var specialKeys = new HashSet<string> { ConfiguredProjectKey.Create(new Microsoft.Build.Execution.ProjectInstance(project)) };
            foreach (var value in new[] { "", "a=b;c|d", "quote\"\\newline\n", "caf\u00e9/\U0001f642" })
            {
                var state = new Microsoft.Build.Execution.ProjectInstance(project, new Dictionary<string, string> { ["A"] = value }, null);
                Check(ConfiguredProjectKey.Create(state) == ConfiguredProjectKey.Create(new Microsoft.Build.Execution.BuildRequestData(state, new[] { "Build" })), "Special value node/request mismatch");
                Check(specialKeys.Add(ConfiguredProjectKey.Create(state)), "Empty/absent or special values collided");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", previous);
            System.Runtime.Loader.AssemblyLoadContext.Default.Resolving -= Resolve;
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("PASS: actual configured-node collision, request parity, order, special values");
    }

    [Fact]
    public void RestoreMetadataReadsEqualLengthRewritesAtSameTimestamp()
    {
        const string assets = "obj/project.assets.json";
        const string first = """
            {"project":{"restore":{"projectPath":"A.csproj","configFilePaths":["A.config"]}},"targets":{"A":{}}}
            """;
        Write(assets, first);
        var stamp = File.GetLastWriteTimeUtc(PathOf(assets));
        Assert.Equal("A.csproj", Assert.Single(NuGetRestoreMetadata.Read(Root)).ProjectPath);
        Write(assets, first.Replace("A", "B", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(PathOf(assets), stamp);
        var updated = Assert.Single(NuGetRestoreMetadata.Read(Root));
        Assert.Equal("B.csproj", updated.ProjectPath);
        Assert.Equal("B.config", Assert.Single(updated.ConfigFilePaths));
        Assert.Equal("B", Assert.Single(updated.Targets));
    }

    [Fact]
    public void MissingTargetLibraryDisablesProjection()
    {
        Write("project.assets.json", """
            {"version":3,"libraries":{},"targets":{"net11.0":{"Missing/1.0":{"type":"package"}}}}
            """);
        var summary = ProjectAssetsSummary.Read(PathOf("project.assets.json"));
        Assert.Null(summary.LibraryAssetFolders);
    }

    [Fact]
    public void FileDigestsStreamingAndSinglePassCopyPreserveCasingAndModes()
    {
        var dir = Directory.CreateTempSubdirectory("file-digests-").FullName;
        try
        {
            foreach (var size in new[] { 0, 17, 131073 })
            {
                var payload = Enumerable.Range(0, size).Select(i => (byte)(i * 31 + 7)).ToArray();
                var source = Path.Combine(dir, $"src-{size}.bin");
                File.WriteAllBytes(source, payload);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(source, (UnixFileMode)0x1ED); // 0755
                }
                var expectedLower = Convert.ToHexStringLower(SHA256.HashData(payload));
                var expectedUpper = Convert.ToHexString(SHA256.HashData(payload));
                var expectedSha512 = Convert.ToBase64String(SHA512.HashData(payload));

                Assert.Equal(expectedLower, FileDigests.Sha256Lower(source));
                Assert.Equal(expectedLower, FileDigests.Sha256Lower(source, out var byteCount));
                Assert.Equal(size, byteCount);
                Assert.Equal(expectedUpper, FileDigests.Sha256Upper(source));
                Assert.Equal((expectedLower, expectedSha512), FileDigests.Sha256And512Lower(source));

                var copyLower = Path.Combine(dir, $"copy-lower-{size}.bin");
                Assert.Equal(expectedLower, FileDigests.CopyAndSha256Lower(source, copyLower, out var mode));
                Assert.Equal(payload, File.ReadAllBytes(copyLower));
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Equal(0x1ED, mode);
                    Assert.Equal((UnixFileMode)0x1ED, File.GetUnixFileMode(copyLower));
                }

                if (!OperatingSystem.IsWindows())
                {
                    var partial = Path.Combine(dir, $"partial-{size}.bin");
                    Assert.ThrowsAny<ArgumentException>(() => FileDigests.CopyAndSha256Lower(source, partial, 0x1000));
                    Assert.False(File.Exists(partial));
                }

                var copyUpper = Path.Combine(dir, $"copy-upper-{size}.bin");
                Assert.Equal(expectedUpper, FileDigests.CopyAndSha256Upper(source, copyUpper));
                Assert.Equal(payload, File.ReadAllBytes(copyUpper));

                var copyBoth = Path.Combine(dir, $"copy-both-{size}.bin");
                Assert.Equal((expectedLower, expectedSha512), FileDigests.CopyAndSha256And512Lower(source, copyBoth));
                Assert.Equal(payload, File.ReadAllBytes(copyBoth));
                File.WriteAllText(copyBoth, "existing");
                Assert.Throws<IOException>(() => FileDigests.CopyAndSha256And512Lower(source, copyBoth));
                Assert.Equal("existing", File.ReadAllText(copyBoth));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SharedProfilePatternContractAndPolicyHelpers()
    {
        var dir = Directory.CreateTempSubdirectory("shared-helpers-").FullName;
        try
        {
            var env = new Dictionary<string, string?> { ["NUGET_PACKAGES"] = "/keep/packages" };
            IsolatedDotnet.ApplyProfile(env, Path.Combine(dir, "home"), includeTemp: false, nugetPackages: null, isWindows: true);
            Assert.Equal("/keep/packages", env["NUGET_PACKAGES"]);
            Assert.Equal(Path.Combine(dir, "home"), env["USERPROFILE"]);
            Assert.Equal(Path.Combine(dir, "home", "AppData", "Roaming"), env["APPDATA"]);
            Assert.Equal(Path.Combine(dir, "home", "AppData", "Local"), env["LOCALAPPDATA"]);
            Assert.False(env.ContainsKey("TEMP"));

            var flat = GraphSourcePattern.Compile("src/*.cs");
            Assert.Equal("src", flat.Directory);
            Assert.Equal("src/", flat.Prefix);
            Assert.False(flat.Recursive);
            Assert.True(flat.Matches("src/A.cs"));
            Assert.False(flat.Matches("src/.hidden.cs"));
            Assert.False(flat.Matches("src/sub/A.cs"));

            var recursive = GraphSourcePattern.Compile("src/**/*.cs");
            Assert.True(recursive.Recursive);
            Assert.True(recursive.Matches("src/A.cs"));
            Assert.True(recursive.Matches("src/sub/deep/A.cs"));
            Assert.False(recursive.Matches("src/obj/A.cs"));
            Assert.False(recursive.Matches("src/bin/A.cs"));
            Assert.False(recursive.Matches("src/.hidden/A.cs"));
            Assert.False(recursive.Matches("src/bazel-out/A.cs"));
            Assert.True(recursive.OverlapsDirectory("src/sub"));

            var contract = new GraphContract(5, "A/A.csproj", "11.0.100", [], [], new Dictionary<string, ProjectContract>
            {
                ["A/A.csproj"] = new ProjectContract(
                    ["a.cs"],
                    ["A/bin"],
                    Configurations:
                    [
                        new ProjectConfiguration(
                            new Dictionary<string, string> { ["Configuration"] = "Release" },
                            ["b.cs"],
                            ["A/obj"],
                            DependencyCopies: new Dictionary<string, string> { ["A/bin/B.dll"] = "B/bin/B.dll" },
                            OutputFiles: ["A/out.txt"],
                            CompileGlobs: ["A/*.cs"])
                    ],
                    OutputFiles: ["A/root.txt"],
                    CompileGlobs: ["A/sub/*.cs"])
            });
            contract.RequireVersion(5, "Temporary directories");
            Assert.Throws<InvalidDataException>(() => contract.RequireVersion(6, "Entry properties"));
            var project = contract.Projects["A/A.csproj"];
            Assert.Equal(["a.cs", "b.cs"], project.AllInputs().ToArray());
            Assert.Equal(["A/bin", "A/obj"], project.AllOutputDirectories().ToArray());
            Assert.Equal(["A/root.txt", "A/out.txt"], project.AllOutputFiles().ToArray());
            Assert.Equal(["A/sub/*.cs", "A/*.cs"], project.AllCompileGlobs().ToArray());
            Assert.Single(project.AllDependencyCopies());

            Assert.True(RelativePathComponents.IsSimpleAsciiName("Release_1.0-rc1"));
            Assert.False(RelativePathComponents.IsSimpleAsciiName(""));
            Assert.False(RelativePathComponents.IsSimpleAsciiName("a/b"));
            Assert.True(MSBuildPolicy.IsIgnoredWorkspaceEntry(".git", isDirectory: true));
            Assert.True(MSBuildPolicy.IsIgnoredWorkspaceEntry("bazel-bin", isDirectory: true));
            Assert.False(MSBuildPolicy.IsIgnoredWorkspaceEntry("bazel-bin", isDirectory: false));
            Assert.False(MSBuildPolicy.IsIgnoredWorkspaceEntry(".cli", isDirectory: true, includeGeneratedToolDirs: false));
            Assert.True(MSBuildPolicy.IsIgnoredWorkspaceEntry(".cli", isDirectory: true, includeGeneratedToolDirs: true));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
