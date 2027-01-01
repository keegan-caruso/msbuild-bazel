using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

public sealed class SourceSdkArchiveTests : ToolFixture
{
    private void WriteArchive(string path, params (string Name, string Content)[] files)
    {
        using var gzip = new GZipStream(File.Create(PathOf(path)), CompressionLevel.Fastest);
        using var writer = new TarWriter(gzip);
        if (path == "raw.gz")
        {
            // TarWriter gives global headers an absolute name. They are metadata.
            writer.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = "bootstrap" }));
        }
        foreach (var (name, content) in files)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                Mode = UnixFileMode.UserExecute | UnixFileMode.UserRead,
                DataStream = stream,
            });
        }
    }

    private ToolResult SourceTool(params string[] arguments) => DotnetRun([SourceRunner, .. arguments], Root);

    private ToolResult Prepare() =>
        SourceTool("prepare-sdk", "vmr.gz", "rc.gz", "raw.gz", "script", "pin.json",
            "source.tar", "bootstrap.tar", "a.nupkg");

    public SourceSdkArchiveTests()
    {
        WriteArchive("vmr.gz", ("vmr/build.sh", "source"), ("vmr/" + new string('a', 150), "long"));
        WriteArchive("rc.gz", ("./dotnet", "host"));
        WriteArchive("raw.gz", ("a.nupkg", "old"), ("versions.props", "props"), ("nested/ignored.xml", "ignored"));
        Write("script", "build");
        Write("a.nupkg", "new");
        var inventory = Serialize(new Dictionary<string, string> { ["a.nupkg"] = TextHash("new"), ["versions.props"] = TextHash("props") });
        Json("pin.json", new { portableBootstrap = new { inventorySha256 = TextHash(inventory) } });
    }

    [Fact]
    public void PreparesNormalizedSourceAndReplacedBootstrap()
    {
        Prepare().Check();
        using var source = new TarReader(File.OpenRead(PathOf("source.tar")));
        var build = source.GetNextEntry()!;
        Assert.Equal("build.sh", build.Name);
        Assert.True(build.Mode.HasFlag(UnixFileMode.UserExecute));
        Assert.Equal(1980, build.ModificationTime.Year);
        Assert.Equal(default(DateTimeOffset), Assert.IsType<GnuTarEntry>(build).AccessTime);
        Assert.Equal(new string('a', 150), source.GetNextEntry()!.Name);
        Assert.Equal("build-native.sh", source.GetNextEntry()!.Name);
        using var bootstrap = new TarReader(File.OpenRead(PathOf("bootstrap.tar")));
        Assert.Equal(".dotnet/dotnet", bootstrap.GetNextEntry()!.Name);
        var packages = bootstrap.GetNextEntry()!;
        Assert.Equal("prereqs/packages/archive/Private.SourceBuilt.Artifacts.Bootstrap.tar.gz", packages.Name);
        using var nested = new TarReader(new GZipStream(packages.DataStream!, CompressionMode.Decompress));
        Assert.Equal("versions.props", nested.GetNextEntry()!.Name);
        var replacement = nested.GetNextEntry()!;
        Assert.Equal("a.nupkg", replacement.Name);
        Assert.Equal("new", new StreamReader(replacement.DataStream!).ReadToEnd());
        Assert.Null(nested.GetNextEntry());
    }

    [Fact]
    public void PreparedSdkInputsHaveTheSamePermissionsForRootAndNonRootWorkers()
    {
        using (var gzip = new GZipStream(File.Create(PathOf("vmr.gz")), CompressionLevel.Fastest))
        using (var writer = new TarWriter(gzip))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "vmr/src/") { Mode = (UnixFileMode)0x1fd });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "vmr/src/LICENSE.txt") { Mode = (UnixFileMode)0x1b4 });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "vmr/build.sh") { Mode = (UnixFileMode)0x1ff });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "vmr/build") { Mode = (UnixFileMode)0x1ff, LinkName = "build.sh" });
        }

        Prepare().Check();
        using var source = new TarReader(File.OpenRead(PathOf("source.tar")));
        Assert.Equal((UnixFileMode)0x1ed, source.GetNextEntry()!.Mode);
        Assert.Equal((UnixFileMode)0x1a4, source.GetNextEntry()!.Mode);
        Assert.Equal((UnixFileMode)0x1ed, source.GetNextEntry()!.Mode);
        Assert.Equal((UnixFileMode)0x1ff, source.GetNextEntry()!.Mode);
        using var bootstrap = new TarReader(File.OpenRead(PathOf("bootstrap.tar")));
        Assert.Equal(UnixFileMode.UserExecute | UnixFileMode.UserRead, bootstrap.GetNextEntry()!.Mode);
    }

    [Theory]
    [InlineData("runtime")]
    [InlineData("compiler")]
    [InlineData("fsharp")]
    [InlineData("aspnetcore")]
    [InlineData("windowsdesktop")]
    [InlineData("source")]
    public void ComponentArchivesIsolateEditsAndPreserveSharedMetadata(string component)
    {
        void Split(string edit)
        {
            string Content(string part) => part == component ? edit : part;
            WriteArchive("vmr.gz", ("vmr/src/runtime/src/coreclr/file.cpp", Content("runtime")),
                ("vmr/src/source-build-assets/src/package", "assets"),
                ("vmr/src/runtime/eng/build", Content("source")), ("vmr/src/runtime/src-other/file", "shared"),
                ("vmr/src/aspnetcore/src/Http/server.cs", Content("aspnetcore")),
                ("vmr/src/aspnetcore/eng/build", "metadata"), ("vmr/src/windowsdesktop/src/pack", Content("windowsdesktop")),
                ("vmr/src/winforms/src/template", "template"), ("vmr/src/wpf/src/tool", "tool"),
                ("vmr/src/roslyn/src/compiler", Content("compiler")), ("vmr/src/fsharp/src/file", Content("fsharp")),
                ("vmr/src/fsharp/tests/file", "test"), ("vmr/src/sdk/src/targets", "packaging"));
            SourceTool("prepare-sdk", "vmr.gz", "rc.gz", "raw.gz", "script", "pin.json",
                "source.tar", "bootstrap.tar", "--split-sources", "a.nupkg").Check();
        }

        string[] Members(string path)
        {
            using var reader = new TarReader(File.OpenRead(PathOf(path)));
            List<string> names = [];
            while (reader.GetNextEntry() is { } entry) names.Add(entry.Name);
            return names.ToArray();
        }

        Split("first");
        Assert.Equal(["src/runtime/eng/build", "src/runtime/src-other/file", "src/aspnetcore/eng/build",
            "src/sdk/src/targets", "build-native.sh"], Members("source.tar"));
        Assert.Equal(["src/runtime/src/coreclr/file.cpp", "src/source-build-assets/src/package"], Members("runtime.tar"));
        Assert.Equal(["src/windowsdesktop/src/pack"], Members("windowsdesktop.tar"));
        Assert.Equal(["src/winforms/src/template", "src/wpf/src/tool", "src/roslyn/src/compiler"], Members("compiler.tar"));
        Assert.Equal(["src/aspnetcore/src/Http/server.cs"], Members("aspnetcore.tar"));
        Assert.Equal(["src/fsharp/src/file", "src/fsharp/tests/file"], Members("fsharp.tar"));
        var before = new[] { "source.tar", "bootstrap.tar", "runtime.tar", "compiler.tar", "fsharp.tar", "aspnetcore.tar", "windowsdesktop.tar" }
            .ToDictionary(path => path, FileHash);
        Split("second");
        Assert.Equal([component + ".tar"], before.Keys.Where(path => FileHash(path) != before[path]).ToArray());
    }

    private void Package(params string[] arguments) =>
        DotnetRun([SourceRunner, .. arguments], Root, new Dictionary<string, string?> { ["PATH"] = "" }).Check();

    [Fact]
    public void InstallerUsesOriginalModesAndRelativeLinks()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("sdk/bin/tool", "binary");
        File.SetUnixFileMode(PathOf("sdk/bin/tool"), (UnixFileMode)0x124);
        var longName = new string('x', 140);
        string[] entries = ["bin-peer\t755\t\td", "bin\t751\t\td", "bin/tool\t744\t\tf", "empty\t755\t\td", "bin/link\t777\t../empty\tl",
            $"bin/long\t777\t{longName}\tl", $"bin/{longName}\t755\t\td"];
        File.WriteAllLines(PathOf("modes"), entries);
        Package("sdk-archive", "sdk", "one.tar.gz", "modes");
        File.WriteAllLines(PathOf("modes"), entries.Reverse());
        Package("sdk-archive", "sdk", "two.tar.gz", "modes");
        Assert.Equal(Bytes("one.tar.gz"), Bytes("two.tar.gz"));

        Package("sdk-layout", "one.tar.gz", "unpacked", "full", "", "", "", "", "", "");
        Assert.Equal("binary", Read("unpacked/bin/tool"));

        // Readers that apply the ustar prefix to GNU entries must still see "." at the root.
        using (var raw = new GZipStream(File.OpenRead(PathOf("one.tar.gz")), CompressionMode.Decompress))
        {
            Span<byte> header = stackalloc byte[512];
            raw.ReadExactly(header);
            Assert.Equal(new byte[24], header.Slice(345, 24).ToArray());
        }
        using var tar = new TarReader(new GZipStream(File.OpenRead(PathOf("one.tar.gz")), CompressionMode.Decompress));
        var members = new Dictionary<string, (TarEntryType Type, int Mode, string? Target)>();
        while (tar.GetNextEntry() is { } entry)
        {
            Assert.Equal(DateTimeOffset.UnixEpoch, entry.ModificationTime);
            Assert.Equal(0, entry.Uid);
            Assert.Equal(0, entry.Gid);
            members.Add(entry.Name, (entry.EntryType, (int)entry.Mode, entry.LinkName));
            if (entry.Name == "bin/tool") Assert.Equal("binary", new StreamReader(entry.DataStream!).ReadToEnd());
        }
        Assert.Equal([".", "bin", "bin/link", "bin/long", "bin/tool", "bin/" + longName, "bin-peer", "empty"], members.Keys.ToArray());
        Assert.Equal((TarEntryType.SymbolicLink, 0x1ff, longName), members["bin/long"]);
        Assert.Equal(0x1e9, members["bin"].Mode);
        Assert.Equal(0x1e4, members["bin/tool"].Mode);
        Assert.Equal(TarEntryType.Directory, members["empty"].Type);
        Assert.Equal((TarEntryType.SymbolicLink, 0x1ff, "../empty"), members["bin/link"]);
    }

    private void Elf(string path, string arch, string marker)
    {
        Write(path, "");
        byte[] header = [0x7f, 69, 76, 70, 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, (byte)(arch == "x64" ? 62 : 183), 0];
        File.WriteAllBytes(PathOf(path), [.. header, .. Encoding.UTF8.GetBytes(marker)]);
    }

    [Theory]
    [InlineData("x64")]
    [InlineData("arm64")]
    public void NativeParityReadsOnlyStaticConsumersFromTheRelink(string arch)
    {
        if (OperatingSystem.IsWindows()) return;
        var rid = "debian.13-" + arch;
        string[] tools = [
            $"packs/Microsoft.NETCore.App.Host.{rid}/11.0.1/runtimes/{rid}/native/singlefilehost",
            $"packs/runtime.{rid}.Microsoft.DotNet.ILCompiler/11.0.1/tools/ilc",
            $"sdk/11.0.101/DotnetTools/aspnetcoretools/11.0.1-servicing.26569.104/tools/any/{rid}/libaspnetcoretools.so",
            "sdk/11.0.101/libdotnet-aot.so",
        ];
        var rows = new HashSet<string> { "alias\t777\tdotnet\tl" };
        foreach (var path in tools.Append("dotnet").Append("shared/managed.dll"))
        {
            for (var parent = Path.GetDirectoryName(path); parent?.Length > 0; parent = Path.GetDirectoryName(parent))
                rows.Add($"{parent}\t755\t\td");
            rows.Add($"{path}\t755\t\tf");
            Write("candidate/" + path, tools.Contains(path) ? "stale" : "expected");
            Write("relinked/" + path, tools.Contains(path) ? "expected" : "unused");
            Write("fresh/" + path, "expected");
        }
        File.WriteAllLines(PathOf("modes"), rows);
        File.WriteAllLines(PathOf("reference"), rows.Reverse());
        ToolResult Verify(string root = "fresh") => SourceTool("sdk-native-parity", "linux-" + arch,
            "candidate", "modes", "relinked", "modes", root, "reference", "results");
        Verify().Check();
        Assert.Equal($"Matched 6 regular files and {rows.Count} installer entries, including 4 static consumers.\n", Read("results"));
        Verify("relinked").Reject("independent installer roots");
        foreach (var tool in tools)
        {
            Write("relinked/" + tool, "stale");
            Verify().Reject(tool);
            Write("relinked/" + tool, "expected");
        }
        Write("candidate/shared/managed.dll", "changed");
        Verify().Reject("shared/managed.dll");
        File.WriteAllLines(PathOf("reference"), rows.Select(row => row.Replace("alias\t777\tdotnet", "alias\t777\tshared")));
        Verify().Reject("link targets or modes");
        File.WriteAllLines(PathOf("reference"), rows.Select(row => row.Replace("dotnet\t755", "dotnet\t644")));
        Verify().Reject("link targets or modes");
    }

    [Theory]
    [InlineData("x64")]
    [InlineData("arm64")]
    public void RuntimeEditsValidateEachLibraryAndRetainThePackLinks(string arch)
    {
        if (OperatingSystem.IsWindows()) return;
        const string shared = "shared/Microsoft.NETCore.App/11.0.1/";
        var aliases = $"packs/Microsoft.NETCore.App.Runtime.debian.13-{arch}/11.0.1/runtimes/debian.13-{arch}/native/";
        var placements = new Dictionary<string, string>
        {
            ["jit"] = shared + "libclrjit.so",
            ["coreclr"] = shared + "libcoreclr.so",
            ["fxr"] = "host/fxr/11.0.1/libhostfxr.so",
            ["muxer"] = "dotnet",
            ["policy"] = shared + "libhostpolicy.so",
        };
        var rows = new HashSet<string>();
        void Add(string path, string link = "")
        {
            for (var parent = Path.GetDirectoryName(path); parent?.Length > 0; parent = Path.GetDirectoryName(parent))
                rows.Add($"{parent}\t755\t\td");
            rows.Add(link == "" ? $"{path}\t755\t\tf" : $"{path}\t777\t{link}\tl");
        }
        foreach (var (name, path) in placements)
        {
            Add(path);
            Elf("vmr/" + path, arch, name);
            Elf("before." + name, arch, name);
            Elf("after." + name, arch, name + "-edit");
            if (name != "muxer") Add(aliases + Path.GetFileName(path), "../../../../../../" + path);
        }
        Add("sdk/dotnet/info.txt");
        Write("vmr/sdk/dotnet/info.txt", "unrelated");
        Add(shared + "System.Private.CoreLib.dll");
        Write("vmr/" + shared + "System.Private.CoreLib.dll", "unchanged");
        File.WriteAllLines(PathOf("modes"), rows);
        foreach (var component in placements.Keys.Append("host"))
        {
            string[] groups = component == "host" ? ["muxer", "fxr", "policy"] : [component];
            string[] common = ["vmr", "modes", component, "linux-" + arch, component];
            Package(["sdk-native-base", .. common, .. groups.Select(name => "before." + name), component + ".modes"]);
            Package(["sdk-native-edit", .. common, .. groups.Select(name => "after." + name)]);
            Assert.False(Directory.Exists(PathOf(component, "packs")));
            Package(["sdk-native-packs", .. common, .. groups.Select(name => "after." + name)]);
            foreach (var (name, path) in placements)
            {
                var expected = Bytes((groups.Contains(name) ? "after." : "before.") + name);
                Assert.Equal(expected, Bytes(component + "/" + path));
                if (name != "muxer") Assert.Equal(expected, Bytes(component + "/" + aliases + Path.GetFileName(path)));
            }
            Assert.Equal("unchanged", Read(component + "/" + shared + "System.Private.CoreLib.dll"));
        }
        Elf("foreign", arch == "x64" ? "arm64" : "x64", "jit");
        SourceTool("sdk-native-edit", "vmr", "modes", "foreign-sdk", "linux-" + arch, "jit", "foreign").Reject("ELF binary");
        SourceTool("sdk-native-base", "vmr", "modes", "bad-sdk", "linux-" + arch, "jit", "before.coreclr", "bad.modes").Reject("differs from the VMR SDK");
    }

    [Theory]
    [InlineData("x64")]
    [InlineData("arm64")]
    public void NativeEditReassemblesBothCopiesAndPreservesTheInstaller(string arch)
    {
        if (OperatingSystem.IsWindows()) return;
        const string shared = "shared/Microsoft.NETCore.App/11.0.1/libSystem.Native.so";
        const string reference = "packs/Microsoft.NETCore.App.Ref/11.0.1/ref/net11.0/System.Runtime.dll";
        var runtime = $"11.0.1/runtimes/debian.13-{arch}/native/libSystem.Native";
        var aot = $"packs/Microsoft.NETCore.App.Runtime.NativeAOT.debian.13-{arch}/{runtime}";
        var link = $"packs/Microsoft.NETCore.App.Runtime.debian.13-{arch}/{runtime}.so";
        const string target = "../../../../../../" + shared;
        var files = new Dictionary<string, string>
        {
            ["dotnet"] = "host", ["sdk/csc.dll"] = "compiler", [reference] = "reference",
            [shared] = "old", [aot + ".so"] = "old", [aot + ".a"] = "!<arch>\nold-static",
        };
        var entries = new HashSet<string> { $"{link}\t777\t{target}\tl", "packs/empty\t755\t\td" };
        foreach (var path in files.Keys.Append(link))
        {
            for (var parent = Path.GetDirectoryName(path); parent?.Length > 0; parent = Path.GetDirectoryName(parent))
                entries.Add($"{parent}\t755\t\td");
            if (path == link) continue;
            entries.Add($"{path}\t755\t\tf");
            if (path.EndsWith(".so")) Elf("sdk/" + path, arch, "old");
            else Write("sdk/" + path, files[path]);
        }
        File.WriteAllLines(PathOf("modes"), entries);
        Elf("clean.so", arch, "old");
        Write("clean.a", "!<arch>\nold-static");
        Elf("edit.so", arch, "new");
        Write("edit.a", "!<arch>\nnew-static");
        ToolResult Project(string root) =>
            SourceTool("sdk-native-base", "sdk", "modes", root, "linux-" + arch, "system_native", "clean.so", "clean.a", root + ".modes");
        Package("sdk-archive", "sdk", "original.tar.gz", "modes");
        foreach (var (root, input) in new[] { ("noop", "clean"), ("change", "edit"), ("revert", "clean") })
        {
            Project(root).Check();
            Assert.False(File.Exists(PathOf(root, shared)));
            Assert.Equal(Bytes("modes"), Bytes(root + ".modes"));
            Package("sdk-native-edit", "sdk", root + ".modes", root, "linux-" + arch, "system_native", input + ".so", input + ".a");
            Assert.False(Directory.Exists(PathOf(root, "packs")));
            Package("sdk-native-packs", "sdk", root + ".modes", root, "linux-" + arch, "system_native", input + ".so", input + ".a");
            Assert.Equal(target, new FileInfo(PathOf(root, link)).LinkTarget);
            Assert.Equal(Bytes(input + ".so"), Bytes(root + "/" + link));
            Assert.True(Directory.Exists(PathOf(root, "packs/empty")));
            foreach (var path in files.Keys)
            {
                var expected = path == aot + ".a" ? input + ".a" :
                    path == shared || path == aot + ".so" ? input + ".so" : "sdk/" + path;
                Assert.Equal(Bytes(expected), Bytes(root + "/" + path));
                Assert.Equal((UnixFileMode)0x1ed, File.GetUnixFileMode(PathOf(root, path)));
            }
            Package("sdk-archive", root, root + ".tar.gz", root + ".modes");
            if (input == "clean") Assert.Equal(Bytes("original.tar.gz"), Bytes(root + ".tar.gz"));
        }
        Write("sdk/" + aot + ".a", "stale");
        Project("stale-static").Reject("differs from the VMR SDK");
        Write("sdk/" + aot + ".a", "!<arch>\nold-static");
        Write("sdk/" + aot + ".so", "stale");
        Project("stale-copy").Reject("differs from the VMR SDK");
        File.AppendAllText(PathOf("modes"), "sdk/libSystem.Native.so\t755\t\tf\n");
        Project("drift").Reject("Unexpected SDK layout for system_native");
    }

    [Theory]
    [InlineData("../escape\t755\t\td", "Unsafe logical path")]
    [InlineData("link\t777\t/absolute\tl", "Unsafe SDK link")]
    [InlineData("link\t777\t../sdk/tool\tl", "Unsafe SDK link")]
    [InlineData("link\t777\tmissing\tl", "Missing SDK link")]
    [InlineData("link\t777\ttool\tl\nlink/file\t644\t\tf", "Invalid SDK parent")]
    [InlineData("tool\t644\t\tf", "duplicate member")]
    public void RejectsInvalidInstallerMetadata(string entry, string message)
    {
        if (OperatingSystem.IsWindows()) return;
        Write("sdk/tool", "binary");
        Write("modes", "tool\t744\t\tf\n" + entry + "\n");
        SourceTool("sdk-archive", "sdk", "out.tar.gz", "modes").Reject(message);
    }

    [Fact]
    public void RuntimeDereferencesSandboxLinksAndRemovesWriteBits()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("source", "host");
        File.SetUnixFileMode(PathOf("source"), (UnixFileMode)0x1ed);
        Write("layout/shared/a file", "assembly");
        File.SetUnixFileMode(PathOf("layout/shared/a file"), (UnixFileMode)0x1a4);
        File.CreateSymbolicLink(PathOf("layout/dotnet"), PathOf("source"));
        Package("runtime-archive", "layout", "runtime.tar.gz");
        Package("runtime-inventory", "layout", "layout.inventory");
        Assert.Equal($"644 shared/a file\n755 dotnet\n{TextHash("host")}  ./dotnet\n{TextHash("assembly")}  ./shared/a file\n", Read("layout.inventory"));
        using var tar = new TarReader(new GZipStream(File.OpenRead(PathOf("runtime.tar.gz")), CompressionMode.Decompress));
        Assert.Equal(".", tar.GetNextEntry()!.Name);
        var host = tar.GetNextEntry()!;
        Assert.Equal("dotnet", host.Name);
        Assert.Equal(TarEntryType.RegularFile, host.EntryType);
        Assert.Equal(0x16d, (int)host.Mode);
        Assert.Equal("host", new StreamReader(host.DataStream!).ReadToEnd());
        Assert.Equal(0x16d, (int)tar.GetNextEntry()!.Mode);
        Assert.Equal(0x124, (int)tar.GetNextEntry()!.Mode);
        Assert.Null(tar.GetNextEntry());
    }

    [Fact]
    public void RejectsChangedPackage()
    {
        Write("a.nupkg", "tampered");
        Prepare().Reject("identity mismatch");
    }

    [Theory]
    [InlineData("vmr/../escape", "Unsafe logical path")]
    [InlineData("vmr/file", "Duplicate SDK member")]
    [InlineData("other/file", "Unexpected source root")]
    public void RejectsInvalidSource(string member, string message)
    {
        WriteArchive("vmr.gz", ("vmr/file", "source"), (member, "invalid"));
        Prepare().Reject(message);
    }

    [Theory]
    [InlineData("linux-arm64", "linux-arm64", true)]
    [InlineData("debian.13-arm64", "linux-arm64", true)]
    [InlineData("ubuntu.26.04-arm64", "linux-arm64", true)]
    [InlineData("linux-x64", "linux-x64", true)]
    [InlineData("debian.13-x64", "linux-x64", true)]
    [InlineData("debian.13-x64", "linux-arm64", false)]
    [InlineData("linux-arm64", "linux-x64", false)]
    [InlineData("../bad-arm64", "linux-arm64", false)]
    [InlineData("missing", "linux-arm64", false)]
    [InlineData("duplicate", "linux-arm64", false)]
    public void ConstructsPortableAndBootstrapApphostPacks(string rid, string portable, bool valid)
    {
        string member = $"11.0.1/runtimes/{portable}/native/apphost";
        const string host = "packs/Microsoft.NETCore.App.Host.";
        string Identifier(string value) => $"<NETCoreSdkRuntimeIdentifier>{value}</NETCoreSdkRuntimeIdentifier>";
        var properties = rid switch
        {
            "missing" => "",
            "duplicate" => Identifier("linux-arm64") + Identifier("debian.13-arm64"),
            _ => Identifier(rid),
        };
        Write("compiler/sdk/11.0.101/Microsoft.NETCoreSdk.BundledVersions.props",
            $"<Project>\r\n<PropertyGroup>{properties}</PropertyGroup>\r\n</Project>");
        foreach (var path in new[] { "compiler/dotnet", "compiler/host/fxr", "compiler/shared/core",
            "compiler/packs/Microsoft.AspNetCore.App.Ref/web", "ref/core", "runtime/core", "source host" })
            Write(path, path);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(PathOf("source host"), (UnixFileMode)0x1ed);
        Json("request.json", new { output = "apphost" });
        Write("params", Serialize(new { source = "source host", path = member }) + "\n");
        DotnetRun([ArtifactRunner, "layout", "request.json", "@params"], Root).Check();
        foreach (var kind in new[] { "file", "tree" })
        {
            var result = SourceTool("pack-sdk-layout", "compiler", kind, member, kind,
                "ref", "runtime", kind == "file" ? "source host" : "apphost");
            if (!valid)
            {
                result.Reject("NETCoreSdkRuntimeIdentifier");
                continue;
            }
            result.Check();
            Assert.Equal("runtime/core", Read($"{kind}/packs/Microsoft.NETCore.App.Runtime.{portable}/core"));
            foreach (var name in new[] { portable, rid })
            {
                var file = PathOf(kind, host + name, "11.0.1/runtimes", name, "native/apphost");
                Assert.Equal("source host", File.ReadAllText(file));
                if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)0x1ed, File.GetUnixFileMode(file));
            }
        }
    }

    [Fact]
    public void ChecksBothRuntimeStamps()
    {
        foreach (var name in new[] { "dotnet", "host/fxr/11.0.1/libhostfxr.so", "LICENSE.txt", "ThirdPartyNotices.txt" })
            Write(name, name);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(PathOf("dotnet"), (UnixFileMode)0x1ed);
        const string core = "shared/Microsoft.NETCore.App/11.0.1/.version";
        const string web = "shared/Microsoft.AspNetCore.App/11.0.1/.version";
        foreach (var error in new[] { "", core, web })
        {
            Write(core, (error == core ? "wrong" : "revision") + "\n11.0.1\n");
            Write(web, "revision\n" + (error == web ? "11.0.0" : "11.0.1") + "\n");
            var result = SourceTool("source-runtime-layout", error == "" ? "ok" : error == core ? "core" : "web",
                "revision", "dotnet", "host", "shared", "LICENSE.txt", "ThirdPartyNotices.txt");
            if (error == "")
            {
                result.Check();
                Assert.Equal(Read(web), Read("ok/" + web));
            }
            else
            {
                result.Reject("VMR commit revision");
            }
        }
    }

    [Fact]
    public void RecompressionPreservesTarBytesAndChecksums()
    {
        if (OperatingSystem.IsWindows()) return;
        var tool = Tool("Zstd");
        using (var gzip = new GZipStream(File.Create(PathOf("sdk.tar.gz")), CompressionLevel.Fastest))
        using (var writer = new TarWriter(gzip))
        {
            using var host = new MemoryStream("host"u8.ToArray());
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "dotnet") { Mode = (UnixFileMode)0x1ed, DataStream = host });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "sdk/link") { LinkName = "../dotnet" });
        }
        foreach (var name in new[] { "first", "second" })
        {
            Package("sdk-zstd", tool, "sdk.tar.gz", name + ".tar.zst", name + ".json");
        }
        var compressed = Bytes("first.tar.zst");
        Assert.Equal(compressed, Bytes("second.tar.zst"));
        Assert.Equal(Read("first.json"), Read("second.json"));
        Run(tool, ["-d", "first.tar.zst", "-o", "decoded.tar"], Root).Check();
        using var original = new GZipStream(File.OpenRead(PathOf("sdk.tar.gz")), CompressionMode.Decompress);
        using var tar = new MemoryStream();
        original.CopyTo(tar);
        Assert.Equal(tar.ToArray(), Bytes("decoded.tar"));
        using var report = JsonDocument.Parse(Read("first.json"));
        foreach (var (key, file) in new[] { ("upstreamGzipSha256", "sdk.tar.gz"), ("tarSha256", "decoded.tar"), ("zstdSha256", "first.tar.zst") })
        {
            Assert.Equal(FileHash(file), report.RootElement.GetProperty(key).GetString());
        }
        Assert.Equal("1.5.7", report.RootElement.GetProperty("zstdVersion").GetString());
        Assert.Equal(1, report.RootElement.GetProperty("compression").GetProperty("checksum_flag").GetInt32());

        File.CreateSymbolicLink(PathOf("input.tar.zst"), "first.tar.zst");
        ToolResult Extract(string output) =>
            DotnetRun([SourceRunner, "sdk-layout", "input.tar.zst", output, "full", "", "", "", "", "", ""],
                Root, new Dictionary<string, string?> { ["SDK_ZSTD"] = tool, ["PATH"] = "" });
        Extract("layout").Check();
        Assert.Equal("host", Read("layout/sdk/link"));
        Assert.Equal("../dotnet", new FileInfo(PathOf("layout/sdk/link")).LinkTarget);
        Assert.Equal((UnixFileMode)0x1ed, File.GetUnixFileMode(PathOf("layout/dotnet")));
        compressed[^1] ^= 1;
        File.WriteAllBytes(PathOf("first.tar.zst"), compressed);
        Assert.NotEqual(0, Extract("corrupt").Code);
        File.WriteAllBytes(PathOf("first.tar.zst"), tar.ToArray());
        Assert.NotEqual(0, Extract("uncompressed").Code);
    }

    [Fact]
    public void ExtractsOverlayAndRejectsTraversal()
    {
        WritePackage(PathOf("pack.nupkg"), ("ref/demo", "overlay"));
        foreach (var unsafePath in new[] { false, true })
        {
            var result = SourceTool("sdk-layout", "rc.gz", unsafePath ? "bad" : "layout",
                "full", "Ref", "", "", "", "", "", "pack.nupkg", unsafePath ? "../outside" : "packs/Ref");
            if (unsafePath)
            {
                result.Reject("Unsafe logical path");
            }
            else
            {
                result.Check();
                Assert.Equal("overlay", Read("layout/packs/Ref/ref/demo"));
            }
        }
    }

    [Fact]
    public void SelectsNativeSourcesAndSealsGeneratedVersions()
    {
        if (OperatingSystem.IsWindows()) return;
        const string revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string prefix = "runtime-" + revision + "/";
        const string marker = "@(#)No version information produced";
        var fields = "AssemblyMajor AssemblyMinor FileMajor FileMinor FileBuild FileRevision ProductMajor ProductMinor ProductPatch Product".Split(' ');
        WriteArchive("runtime.gz", (prefix + "eng/Versions.props", """
            <Project><PropertyGroup><ProductVersion>$(MajorVersion).$(MinorVersion).$(PatchVersion)</ProductVersion>
            <MajorVersion>11</MajorVersion><MinorVersion>0</MinorVersion><PatchVersion>1</PatchVersion></PropertyGroup></Project>
            """),
            (prefix + "eng/native/version/_version.h", "00,00,00,00000 \"0.0.0\""),
            (prefix + "eng/native/version/runtime_version.h", string.Concat(fields.Select(f => $"#define Runtime{f}Version 0\n"))),
            (prefix + "eng/native/version/_version.c", marker + "\n" + marker),
            (prefix + "eng/common/native/build.sh", "build"),
            (prefix + "src/native/BUILD", "nested"),
            (prefix + "src/coreclr/file", "coreclr"),
            (prefix + "src/unrelated", "skip"));
        SourceTool("runtime-native-sources", "runtime.gz", revision, "11.0.2", "bad.tar").Reject("Native product version differs");
        foreach (var dest in new[] { "first.tar", "second.tar" })
        {
            SourceTool("runtime-native-sources", "runtime.gz", revision, "11.0.1", dest).Check();
        }
        Assert.Equal(Bytes("first.tar"), Bytes("second.tar"));
        using var reader = new TarReader(File.OpenRead(PathOf("first.tar")));
        Dictionary<string, string> contents = [];
        while (reader.GetNextEntry() is { } file)
            if (file.DataStream != null) contents.Add(file.Name, new StreamReader(file.DataStream).ReadToEnd());
        Assert.Contains("#define RuntimeProductVersion 11.0.1\n", contents["artifacts/obj/runtime_version.h"]);
        Assert.Equal("11,0,1,0 \"11.0.1\"", contents["artifacts/obj/_version.h"]);
        var version = "@(#)Version 11.0.1 @Commit: " + revision;
        Assert.Equal(version + "\n" + version, contents["artifacts/obj/_version.c"]);
        Assert.Equal("nested", contents["src/native/BUILD"]);
        Assert.Equal("build", contents["eng/common/native/build.sh"]);
        Assert.Equal("coreclr", contents["src/coreclr/file"]);
        Assert.DoesNotContain("eng/Versions.props", contents.Keys);
        Assert.DoesNotContain("src/unrelated", contents.Keys);
    }
}
