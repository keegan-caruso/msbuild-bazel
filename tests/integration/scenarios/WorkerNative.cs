using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

internal sealed partial class Scenario
{
    void NativePreparation()
    {
        var helpers = Directory.CreateDirectory(Scratch + "/helpers").FullName;
        TarFile.ExtractToDirectory(Env("NATIVE_HELPERS"), helpers, false);
        var runtime = helpers + "/tests/runtime/";
        foreach (var file in new[] { "NativeBuild.cs.txt", "NativePreparation.cs.txt", "native_action.bzl" })
            Copy(helpers + "/msbuild/source_native/" + file, "native/" + file.Replace(".txt", ""));
        Copy(runtime + "native_inputs.bzl", "native/native_inputs.bzl");
        Copy(runtime + "source_repository.bzl", "source_repository.bzl");
        WorkerWrite("global.json", new { sdk = new { version = "11.0.101", rollForward = "disable" } });
        var metadata = new Uri(Env("SDK_METADATA")).AbsoluteUri;
        Replace("MODULE.bazel", "dotnet.sdk(", $"dotnet.sdk(platforms = [\"linux-arm64\"], metadata_urls = [\"{metadata}\"],");
        Write("native/Task.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><StartupObject>NativePreparation</StartupObject></PropertyGroup></Project>
            """ + "\n");
        Write("native/BUILD.bazel", """
            load(":native_action.bzl", "native_graph_driver")
            load(":native_inputs.bzl", "native_inputs")
            native_graph_driver(name="driver",sources=["NativePreparation.cs"])
            native_inputs(name="sources",commit="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
            """ + "\n");
        Write(BuildFile, "exports_files([\"source_repository.bzl\"])\n");
        Append("MODULE.bazel", """
            bazel_dep(name="rules_pkg",version="1.4.0")
            bazel_dep(name="rules_python",version="2.5.2")
            runtime_source=use_repo_rule("//:source_repository.bzl","runtime_source")
            """ + "\n");
        var template = Read("MODULE.bazel");
        Write("native/driver-contract.json", """
            {"Version":1,"Entry":"Task.csproj","SdkVersion":"11.0.101","Properties":{"Configuration":"Release"},"SharedInputs":[],
            "Projects":{"Task.csproj":{"Inputs":["Task.csproj","NativeBuild.cs","NativePreparation.cs"],"OutputDirectories":["bin/Release/net11.0","obj/Release/net11.0"]}}}
            """);
        const string sources = "//native:sources", tar = "bazel-bin/native/sources.tar", version = "bazel-bin/native/versions/_version.c";
        const string commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", brotli = "src/native/external/brotli/";
        var cache = "--disk_cache=" + Scratch + "/cache";
        void Source(int patch, string body = "changed", bool broken = false)
        {
            var fields = "AssemblyMajor AssemblyMinor FileMajor FileMinor FileBuild FileRevision ProductMajor ProductMinor ProductPatch Product".Split(' ');
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["eng/Versions.props"] = $"<Project><PropertyGroup><ProductVersion>10.0.{patch}</ProductVersion><MajorVersion>{(broken ? 9 : 10)}</MajorVersion><MinorVersion>0</MinorVersion><PatchVersion>{patch}</PatchVersion></PropertyGroup></Project>",
                ["eng/native/version/_version.h"] = "#define VER_PRODUCTVERSION 00,00,00,00000\n#define VER_PRODUCTVERSION_STR \"0.0.0\"\n",
                ["eng/native/version/runtime_version.h"] = string.Concat(fields.Select(f => $"#define Runtime{f}Version 0\n")),
                ["eng/native/version/_version.c"] = "const char *version=\"@(#)No version information produced\";\n",
                ["eng/common/native/common-library.sh"] = "# shared native build helpers\n",
                ["src/native/external/libunwind/README"] = "upstream readme\n",
                ["src/native/body.c"] = body, [brotli + BuildFile] = "# upstream BUILD must remain source data\n",
                [brotli + "fixture.c"] = "nested source", ["src/coreclr/run.sh"] = "#!/bin/sh\nexit 0\n"
            };
            using (var output = File.Create("source-archive"))
            using (var writer = new TarWriter(new GZipStream(output, CompressionMode.Compress), TarEntryFormat.Gnu))
                foreach (var (path, text) in files)
                    writer.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, $"runtime-{commit}/{path}")
                    {
                        DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)), ModificationTime = DateTimeOffset.UnixEpoch,
                        Mode = (UnixFileMode)(path.EndsWith(".sh") ? 493 : 420)
                    });
            var uri = new Uri(Path.GetFullPath("source-archive")).AbsoluteUri;
            Write("MODULE.bazel", template + $"runtime_source(name=\"runtime_source\",urls=[\"{uri}\"],sha256=\"{Hash("source-archive")}\",commit=\"{commit}\")\n");
        }
        const UnixFileMode executable = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        Source(0, "first");
        Bazel("build", sources, cache);
        var entries = WorkerTar(tar);
        Check(entries.ContainsKey(brotli + "fixture.c") && entries[brotli + BuildFile].Text.StartsWith("# upstream BUILD") &&
            !entries.ContainsKey("eng/Versions.props") && (entries["src/coreclr/run.sh"].Mode & executable) != 0 &&
            (entries["artifacts/obj/_version.h"].Mode & executable) == 0, "Source archive layout");
        Contains(entries["artifacts/obj/_version.c"].Text, "10.0.0 @Commit:");
        var hash = Hash(version);
        Source(0);
        Bazel("build", sources, cache, "--execution_log_json_file=" + Temp + "/body.json");
        Check(!Actions(Temp + "/body.json").Any(a => (string?)a["mnemonic"] == "RuntimeNativeVersions" &&
            (bool?)a["cacheHit"] != true) && hash == Hash(version) && WorkerTar(tar)["src/native/body.c"].Text == "changed", "Body-only edit");
        Source(1);
        Bazel("build", sources, cache);
        Contains(Read(version), "Version 10.0.1 @Commit:");
        Source(1, broken: true);
        Contains(Fails("build", sources, cache), "Native product version fields disagree");
        Source(1);
        Bazel("build", sources, cache);

        Write("fixture-deb/DEBIAN/control", """
            Package: fixture
            Version: 1.0
            Architecture: all
            Maintainer: fixture
            Description: declared native tool archive control
            """ + "\n");
        const string tool = "fixture-deb/usr/bin/tool";
        Write(tool, "#!/bin/sh\nprintf \"DECLARED_TOOL\\n\"\n");
        Run("chmod", "+x", tool);
        File.CreateSymbolicLink("fixture-deb/usr/bin/alias", "tool");
        Write("fixture-deb/usr/share/doc/fixture/copyright", "fixture license\n");
        Write("fixture-deb/etc/config", "fixture config\n");
        Directory.CreateDirectory("fixture-deb/etc/empty");
        Directory.CreateSymbolicLink("fixture-deb/usr/bin/config", "../../etc/empty");
        Run("dpkg-deb", "--build", "fixture-deb", "fixture.deb");
        Append(BuildFile, $$"""
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_native_toolchain_packages")
            msbuild_native_toolchain_packages(name="tool_fixture",packages={"fixture.deb":"{{Hash("fixture.deb")}}"},archive=True,archive_empty_dirs=["mnt"])
            filegroup(name="tool_archive",srcs=[":tool_fixture"],output_group="archive")
            """ + "\n");
        const string archive = "bazel-bin/tool_fixture.tar";
        Bazel("build", "//:tool_archive", "--disk_cache=", "--remote_cache=");
        var clean = Hash(archive);
        var tools = WorkerTar(archive, true);
        Check(tools["usr/bin/alias"].Link == "tool" && (tools["usr/bin/tool"].Mode & executable) != 0 &&
            tools["usr/bin/tool"].Text.StartsWith("#!/bin/sh"), "Native package archive");

        Check(tools.ContainsKey("etc/empty") && tools.ContainsKey("mnt") && tools["usr/bin/config"].Link == "../../etc/empty",
            "Native package archive empty directories and link");
        RecoverHttpOutputs(["//:tool_archive"], trace =>
        {
            Check(Actions(trace).Count(a => (string?)a["mnemonic"] == "MSBuildNativeToolchainArchive" && (bool?)a["cacheHit"] != true) == 1,
                "Expected an independent archive action");
            Check(Hash(archive) == clean, "Clean native package archive mismatch");
        }, trace =>
        {
            RemoteHits(trace, ("MSBuildNativeToolchainArchive", 1), ("MSBuildNativeToolchainPackages", 0));
            Check(Hash(archive) == clean, "Recovered native package archive mismatch");
            Console.WriteLine($"Native package archive matched two builds and read-only recovery: {clean}");
        });

        var original = OutputBase;
        void Build(string name, params string[] args)
        {
            OutputBase = Scratch + "/repo-" + name;
            try { Bazel(["build", sources, "--repo_contents_cache=" + Scratch + "/repo-contents", "--disk_cache=", "--remote_cache=", .. args]); }
            finally { Shutdown(); OutputBase = original; }
        }
        Build("seed");
        var seed = Hash(tar);
        File.Move("source-archive", "source-archive.offline");
        Build("consumer", "--repository_disable_download");
        Check(Hash(tar) == seed, "Offline repository contents recovery");
    }

    static Dictionary<string, (UnixFileMode Mode, string Text, string? Link)> WorkerTar(string path, bool epoch = false)
    {
        var entries = new Dictionary<string, (UnixFileMode, string, string?)>();
        using var reader = new TarReader(File.OpenRead(path));
        while (reader.GetNextEntry() is { } item)
        {
            if (epoch) Check(item.ModificationTime == DateTimeOffset.UnixEpoch, item.Name);
            var text = item.DataStream is null ? "" : new StreamReader(item.DataStream).ReadToEnd();
            entries[item.Name.TrimStart('.', '/')] = (item.Mode, text, item.EntryType == TarEntryType.SymbolicLink ? item.LinkName : null);
        }
        return entries;
    }
}
