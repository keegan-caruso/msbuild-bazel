using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;

public sealed class CompileGlobs : ContractFixture
{
    private sealed class ProjectSyncLoadContext(string toolPath, string sdkPath) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(toolPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (resolver.ResolveAssemblyToPath(assemblyName) is { } resolved)
            {
                return LoadFromAssemblyPath(resolved);
            }
            var sdkAssembly = Path.Combine(sdkPath, assemblyName.Name + ".dll");
            return File.Exists(sdkAssembly) ? LoadFromAssemblyPath(sdkAssembly) : null;
        }
    }

    private void SourceGroup()
    {
        Directory.CreateDirectory(PathOf(Sources));
        for (int i = 0; i < 40; i++)
            Write($"{Sources}/Source{i:00}.cs", $"public class Source{i:00} {{}}");
    }

    private static object Globs(params string[] patterns) => new { projectDefaults = new { compileGlobs = patterns } };
    private static object Prepared(string pattern) => new { projectDefaults = new { preparedRestore = true, compileGlobs = new[] { pattern } } };

    private void Move(string source, string target) => File.Move(PathOf(source), PathOf(target));
    private void LinkFirst()
    {
        Move(FirstSource, Sources + "/source.txt");
        File.CreateSymbolicLink(PathOf(FirstSource), "source.txt");
    }

    private void MultiFrameworkGroup()
    {
        SourceGroup();
        Write(App, Project.Replace(Framework, Frameworks).Replace("</Project>",
            $"""<ItemGroup Condition="&apos;$(TargetFramework)&apos; == &apos;net11.0&apos;">{RemoveFirst}</ItemGroup></Project>"""));
    }

    private Dictionary<string, JsonNode> Variants() => Configurations().ToDictionary(
        x => x!["Properties"]!["TargetFramework"]?.ToString() ?? "", x => x!);

    [Fact]
    public void GlobsCompactPrefixesWithPinnedMembership()
    {
        SourceGroup();
        Sync();
        var generated = Read(Bzl);
        Assert.Contains($"\"{Pattern}\"", generated);
        Assert.Contains("\"Source00.cs\"", generated);
        Assert.DoesNotContain($"\"{FirstSource}\"", generated);
        Assert.Contains(FirstSource, Strings(First()["Inputs"]));
        Sync(flags: ["--check"]);
        Move(FirstSource, Sources + "/Renamed.cs");
        var error = Sync(flags: ["--check"], success: false);
        Assert.Contains("stale", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Added " + Sources + "/Renamed.cs", error);
        Assert.Contains("Removed " + FirstSource, error);
        Assert.Contains("bazel run //:sync", error);
        Sync();
    }

    [Fact]
    public void GlobFallbacksPreservePackageRejection()
    {
        void CheckFallback()
        {
            Sync();
            Assert.DoesNotContain("sync_source_globs", Read(Bzl));
        }

        CheckFallback();
        SourceGroup();
        Write(App, Project.Replace("</Project>", $"<ItemGroup>{RemoveFirst}</ItemGroup></Project>"));
        CheckFallback();
        Write(App, Project);
        Write(Sources + "/.Hidden.cs", "public class Hidden {}");
        CheckFallback();
        Delete(Sources + "/.Hidden.cs");
        foreach (var boundary in new[] { "LongDirectoryPrefix/BUILD", "LongDirectoryPrefix/BUILD.bazel" })
        {
            Write(boundary, Package);
            Assert.Contains("root Bazel package", Sync(success: false));
            Delete(boundary);
        }
        LinkFirst();
        CheckFallback();
    }

    [Fact]
    public void GlobsPreserveConfigurationSpecificInputSets()
    {
        MultiFrameworkGroup();
        Sync();
        Assert.Contains($"\"{Pattern}\"", Read(Bzl));
        var variants = Variants();
        Assert.DoesNotContain(FirstSource, Strings(variants["net11.0"]["Inputs"]));
        Assert.Contains(FirstSource, Strings(variants["net11.0-windows"]["Inputs"]));
    }

    [Fact]
    public void ReviewedCompileGlobsKeepGeneratedFilesStable()
    {
        SourceGroup();
        var mappings = Prepared(Pattern);
        Sync(mappings);
        var before = Snapshot();
        Assert.Equal(11, Graph()["Version"]!.GetValue<int>());
        Assert.False(Graph()["Restore"]!.AsObject().ContainsKey("BuildInputs"));
        var selected = First();
        Assert.Equal(new[] { Pattern }, Strings(selected["CompileGlobs"]));
        Assert.DoesNotContain(Strings(selected["Inputs"]), path => path.StartsWith("LongDirectoryPrefix/", StringComparison.Ordinal));
        Assert.Contains($"compile_globs = [\"{Pattern}\"]", Read(Bzl));
        Write(Sources + "/Added.cs", "public class Added {}");
        Sync(mappings, ["--check"]);
        Move(Sources + "/Added.cs", Sources + "/Renamed.cs");
        Sync(mappings, ["--check"]);
        foreach (var file in Directory.GetFiles(PathOf(Sources), "*.cs"))
            File.Delete(file);
        Directory.Delete(PathOf(Sources));
        Sync(mappings, ["--check"]);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void RootCompileGlobTracksNewSourcesWithoutResync()
    {
        var mappings = Prepared("*.cs");
        Write("BUILD.bazel", Package);
        Sync(mappings);
        Write("Extra.cs", "public class Extra {}");
        Sync(mappings, ["--check"]);
    }

    [Fact]
    public void CompileGlobsRequireExactAuthoredCompileOnlySets()
    {
        SourceGroup();
        var mappings = Globs(Pattern);
        foreach (var item in new[] { RemoveFirst, """<AdditionalFiles Include="LongDirectoryPrefix/Sources/*.cs" />""" })
        {
            Write(App, Project.Replace("</Project>", $"<ItemGroup>{item}</ItemGroup></Project>"));
            Assert.Contains("Compile-only", Sync(mappings, success: false));
        }
        Write(App, Project);
        Write(Sources + "/.Hidden.cs", "public class Hidden {}");
        Assert.Contains("Compile-only", Sync(mappings, success: false));
        Delete(Sources + "/.Hidden.cs");
        LinkFirst();
        Assert.Contains("Compile-only", Sync(mappings, success: false));
        Delete(FirstSource);
        Write(FirstSource, "public class Source00 {}");
        foreach (var pattern in new[] { "../*.cs", "LongDirectoryPrefix/**/Nested/*.cs", "obj/*.cs", "LongDirectoryPrefix/Source?.cs" })
            Assert.Contains("workspace-relative", Sync(Globs(pattern), success: false));
        Assert.Contains("distinct", Sync(Globs("*.cs", "*.cs"), success: false));
    }

    [Fact]
    public void RecursiveCompileGlobsTrackNewDirectories()
    {
        SourceGroup();
        var mappings = Prepared("LongDirectoryPrefix/**/*.cs");
        Sync(mappings);
        var before = Snapshot();
        const string nested = Sources + "/New/Deep";
        const string moved = "LongDirectoryPrefix/Moved";
        Directory.CreateDirectory(PathOf(nested));
        Write(nested + "/Added.cs", "public class Added {}");
        Sync(mappings, ["--check"]);
        Directory.CreateDirectory(PathOf(moved));
        Move(nested + "/Added.cs", moved + "/Renamed.cs");
        Sync(mappings, ["--check"]);
        Delete(moved + "/Renamed.cs");
        Directory.Delete(PathOf(moved));
        Sync(mappings, ["--check"]);
        Assert.Equal(before, Snapshot());
        Write(nested + "/BUILD.bazel", Package);
        Assert.Contains("Bazel package", Sync(mappings, success: false));
        Delete(nested + "/BUILD.bazel");
        Directory.Delete(PathOf(nested));
        Directory.CreateSymbolicLink(PathOf(nested), PathOf(Sources));
        Assert.Contains("directory link", Sync(mappings, success: false));
    }

    [Fact]
    public void RootRecursiveGlobExcludesOutputAndHiddenDirectories()
    {
        Write("BUILD.bazel", Package);
        Write(App, Project.Replace("</Project>", """<ItemGroup><Compile Remove="bazel-*/**/*.cs" /></ItemGroup></Project>"""));
        Write("bazel-Named.cs", "public class BazelNamed {}");
        var mappings = Globs("**/*.cs");
        Sync(mappings);
        foreach (var directory in new[] { "bin", "obj", ".hidden" })
        {
            Directory.CreateDirectory(PathOf(directory));
            Write(directory + "/Ignored.cs", "#error Ignored");
        }
        Directory.CreateSymbolicLink(PathOf("bazel-output"), PathOf("bin"));
        Sync(mappings, ["--check"]);
        Write(App, Read(App).Replace("</PropertyGroup>", "<BaseIntermediateOutputPath>generated/</BaseIntermediateOutputPath></PropertyGroup>"));
        Assert.Contains("owned output", Sync(mappings, success: false));
    }

    [Fact]
    public void RecursiveGlobsPreserveBazelPrefixedSourceFilesInPrivateViews()
    {
        Write("bazel-Named.cs", "public class BazelNamed {}");
        Write("inputs.json", """{"inputs":[],"packages":[],"packageLock":null}""");
        var mappings = Globs("**/*.cs");
        string[] flags = ["--inputs", PathOf("inputs.json"), "--runfiles", Root];
        Sync(mappings, flags);
        Sync(mappings, [.. flags, "--check"]);
        Sync(mappings, [.. flags, "--package-build"]);
        Sync(mappings, [.. flags, "--package-build", "--check"]);
    }

    [Fact]
    public void PrivateViewRejectsDanglingDirectoryLinks()
    {
        Write("inputs.json", """{"inputs":[],"packages":[],"packageLock":null}""");
        Directory.CreateSymbolicLink(PathOf("dangling"), PathOf("missing"));
        string[] flags = ["--inputs", PathOf("inputs.json"), "--runfiles", Root];
        Assert.Contains("Directory symlink requires explicit sync inputs", Sync(flags: flags, success: false));
    }

    [Fact]
    public void NuGetUpdateCopyRejectsDanglingDirectorySymlinks()
    {
        var context = new ProjectSyncLoadContext(Runner, SelectedSdk);
        try
        {
            var projectSync = context.LoadFromAssemblyPath(Path.GetFullPath(Runner));
            var nugetUpdateType = projectSync.GetType("RulesMSBuild.ProjectSync.NuGetUpdate", throwOnError: true)!;
            var copy = nugetUpdateType.GetMethod("Copy", BindingFlags.NonPublic | BindingFlags.Static)!;

            var source = PathOf("nuget-source");
            var destination = PathOf("nuget-dest");
            Directory.CreateDirectory(Path.Combine(source, "bin"));
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(source, "App.csproj"), Project);
            Directory.CreateSymbolicLink(Path.Combine(source, "bazel-out"), Path.Combine(source, "bin"));
            var danglingDir = Path.Combine(source, "dangling-dir");
            Directory.CreateSymbolicLink(danglingDir, Path.Combine(source, "missing-dir"));

            var error = Assert.Throws<TargetInvocationException>(() => copy.Invoke(null, [source, destination]));
            var dataError = Assert.IsType<InvalidDataException>(error.InnerException);
            Assert.Contains("NuGet update requires authored files without symlinks", dataError.Message);

            // After removing the dangling symlink, Copy succeeds and skips ignored bazel-out/bin directories.
            if (OperatingSystem.IsWindows())
            {
                Directory.Delete(danglingDir);
            }
            else
            {
                File.Delete(danglingDir);
            }
            var cleanDest = PathOf("nuget-dest-clean");
            Directory.CreateDirectory(cleanDest);
            var originals = Assert.IsType<Dictionary<string, string>>(copy.Invoke(null, [source, cleanDest]));
            Assert.Equal(["App.csproj"], originals.Keys.Order(StringComparer.Ordinal).ToArray());
            Assert.True(File.Exists(Path.Combine(cleanDest, "App.csproj")));
            Assert.False(Directory.Exists(Path.Combine(cleanDest, "bazel-out")));
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void CompileGlobsRemainConfigurationSpecific()
    {
        MultiFrameworkGroup();
        Sync("""{"projects":{"App.csproj":{"frameworkOverrides":{"net11.0-windows":{"compileGlobs":["LongDirectoryPrefix/Sources/*.cs"]}}}}}""");
        var variants = Variants();
        Assert.False(variants["net11.0"].AsObject().ContainsKey("CompileGlobs"));
        Assert.Equal(new[] { Pattern }, Strings(variants["net11.0-windows"]["CompileGlobs"]));
        Assert.DoesNotContain(FirstSource, Strings(variants["net11.0-windows"]["Inputs"]));
    }
}
