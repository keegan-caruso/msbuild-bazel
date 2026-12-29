using System.Formats.Tar;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

internal sealed partial class Qualification
{
    private static string NativeEnvironment => Combine(Rules, "tests/runtime/native_environment.py");
    private static string Release11 => Combine(Rules, "msbuild/source_sdk/pin-linux-arm64-11.json");

    private static string Runtime(string sdk)
    {
        var release = Read(Release11)["releaseManifest"]!;
        return sdk == (string?)release["sdkVersion"]
            ? release["runtimeVersion"]!.ToString()
            : sdk[..sdk.LastIndexOf('.')] + ".0";
    }

    private static void VerifyHost(string path, string arch)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[20];
        int machine = arch == "arm64" ? 183 : 62;
        Require(file.ReadAtLeast(header, header.Length, false) == 20 && header[..6].SequenceEqual("\u007fELF\u0002\u0001"u8)
            && System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) == machine, "Bootstrap SDK host architecture mismatch");
    }

    private static string BootstrapIdentity(string archive)
    {
        SortedDictionary<string, string> members = new(StringComparer.Ordinal);
        foreach (var entry in Entries(archive))
        {
            if (entry.EntryType == TarEntryType.Directory) continue;
            Require(Regular(entry) && members.TryAdd(entry.Name, Hash(entry)), "Duplicate or non-regular bootstrap member");
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Literal(members))));
    }

    private static void Declarations(string workspace, string rules, string arch, JsonNode pin, bool systemBwrap = false,
                                     bool zstd = false, bool managed = false)
    {
        var sdk = pin["releaseManifest"]!["sdkVersion"]!.ToString();
        var runtime = pin["releaseManifest"]!["runtimeVersion"]!.ToString();
        bool split = arch == "arm64" && sdk == "11.0.101" && runtime == "11.0.1";
        Require(!managed || split, "Managed extraction requires the qualified ARM64 SDK 11 pin");
        var metadata = arch == "x64" ? ",metadata_urls=[" + Literal(new Uri(Combine(rules, "tests/integration/sdk-10.0.400.metadata.json")).AbsoluteUri) + "]" : "";
        List<string> module = [
            "module(name=\"source_sdk_action\")",
            "bazel_dep(name=\"platforms\",version=\"1.1.0\")",
            "bazel_dep(name=\"rules_msbuild\",version=\"0.0.0\")"
        ];
        if (zstd)
        {
            module.Add("""bazel_dep(name="rules_python",version="2.5.2")""");
            module.Add("""python=use_extension("@rules_python//python/extensions:python.bzl","python")""");
            module.Add("""python.toolchain(python_version="3.15")""");
        }
        if (split) module.Add("bazel_dep(name=\"rules_cc\",version=\"0.2.31\")");
        module.Add($"local_path_override(module_name=\"rules_msbuild\",path={Literal(rules)})");
        module.Add("dotnet=use_extension(\"@rules_msbuild//msbuild:extensions.bzl\",\"dotnet\")");
        module.Add($"dotnet.sdk(name=\"controller\",version=\"10.0.400\",platforms=[\"linux-{arch}\"]{metadata})");
        module.Add("use_repo(dotnet,\"controller\")");
        module.Add(split
            ? "register_toolchains(\"//:produced_managed_registered\",\"//:produced_managed_native_runtime_registered\",\"//:produced_runtime_registered\")"
            : "register_toolchains(\"//:produced_registered\",\"//:produced_runtime_registered\")");
        File.WriteAllLines(Combine(workspace, "MODULE.bazel"), module);

        void Stage(string name) => File.Copy(Combine(Here, name), Combine(workspace, name));
        Stage("sdk_declarations.bzl");
        List<string> build = ["load(\":sdk_declarations.bzl\", \"sdk_targets\")"];
        string layout = "{}", strip = "";
        if (split)
        {
            Stage("runtime_strip.bzl");
            build.Add("load(\":runtime_strip.bzl\", \"stripped_runtime\")");
            strip = ",strip_runtime=stripped_runtime";
            var inventory = Read(Combine(Here, "sdk-layout-linux-arm64-11.json"));
            Require((string?)inventory["sdkVersion"] == sdk, "Pinned SDK layout version mismatch");
            var packs = inventory["packNames"]!.Deserialize<string[]>()!;
            var aot = packs.Where(name => name.Contains(".NativeAOT.") || name.EndsWith(".ILCompiler", StringComparison.Ordinal));
            layout = $"dict(split_frameworks=True,sdk_version={Literal(sdk)},sdk_files={Literal(inventory["files"]!)},"
                + $"sdk_directories={Literal(inventory["directories"]!)},pack_names={Literal(packs)},native_aot_packs={Literal(aot)})";
        }
        if (zstd)
        {
            Stage("sdk_zstd.py");
            build.Add("""load("@rules_python//python:defs.bzl","py_binary")""");
            build.Add("""py_binary(name="zstd_tool",srcs=["sdk_zstd.py"],main="sdk_zstd.py",python_version="3.15")""");
        }
        build.Add($"sdk_targets(sdk_version={Literal(sdk)},runtime_version={Literal(runtime)},architecture={Literal(arch)},"
            + $"layout={layout},managed_only={managed},zstd={zstd},system_bwrap={systemBwrap}{strip})");
        File.WriteAllLines(Combine(workspace, "BUILD.bazel"), build);
    }

    private string BuildScript(string arch, JsonNode pin, bool full)
    {
        var prefix = Run(Rules, [NativeEnvironment, "sdk-prefix", arch], executable: Python).Output;
        string branding = (string?)pin["branding"] ?? "rtm";
        if (branding != "") branding = " --branding " + branding;
        var patch = (bool?)pin["applyIdentityModelPatch"] != false ? "patch -p1 < identitymodel.patch\n" : "";
        if ((bool?)pin["extractWithoutOwnership"] == true) patch += "export TAR_OPTIONS=--no-same-owner\n";
        var script = prefix + "export DOTNET_PROCESSOR_COUNT=2 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false NuGetAudit=false\n" +
            patch + $$"""
            ./prep-source-build.sh --no-sdk --no-bootstrap --no-artifacts --no-prebuilts > preparation.log 2>&1 || { tail -100 preparation.log; exit 1; }
            /usr/bin/time -v -o build.time ./build.sh -sb --clean-while-building --configuration Release --arch {{arch}} --official-build-id {{pin["releaseManifest"]!["officialBuildId"]}}{{branding}} --source-repository https://github.com/dotnet/dotnet --source-version {{pin["sourceRevision"]}} /p:BuildInParallel=false > build.log 2>&1 || { tail -120 build.log; grep -R -m2 "error NU" artifacts/log src/source-build-reference-packages/artifacts/log 2>/dev/null | head -40 || true; exit 1; }
            mapfile -t archives < <(find artifacts/assets/Release/Sdk -name 'dotnet-sdk-*.tar.gz')
            test "${#archives[@]}" = 1
            mkdir result
            cp "${archives[0]}" result/sdk.tar.gz
            artifacts/obj/extracted-dotnet-sdk/dotnet --info > sdk-info.txt
            """ + "\n";
        const string tar = "tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -cf result.tar ";
        const string logs = "preparation.log build.log build.time sdk-info.txt";
        if (full) return script + tar + logs + " artifacts/log\n";
        return script + """
            mkdir evidence
            tail -c 65536 preparation.log > evidence/preparation.log
            tail -c 65536 build.log > evidence/build.log
            cp build.time sdk-info.txt evidence/
            """ + "\n" + tar + "-C evidence " + logs + "\n";
    }

    // Rebuild each header from the effective path. Original PAX records must never restore a
    // removed VMR prefix or nondeterministic owner/time fields. ZIP requires 1980 or later.
    private static GnuTarEntry Header(string name, TarEntryType type, UnixFileMode mode, string? link = null)
    {
        var epoch = DateTimeOffset.FromUnixTimeSeconds(315532800);
        var entry = new GnuTarEntry(type, name)
        {
            Mode = mode, Uid = 0, Gid = 0, UserName = "", GroupName = "",
            ModificationTime = epoch, AccessTime = epoch, ChangeTime = epoch
        };
        if (link != null)
            entry.LinkName = type == TarEntryType.SymbolicLink && link.StartsWith('/')
                ? GetRelativePath(GetDirectoryName("/" + name)!, link) : link;
        return entry;
    }

    private static void AddTree(TarWriter tar, string root, string name)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var path = Combine(root, name);
        var info = new FileInfo(path);
        if (info.LinkTarget is string target)
            tar.WriteEntry(Header(name, TarEntryType.SymbolicLink, (UnixFileMode)511, target));
        else if (Directory.Exists(path))
        {
            tar.WriteEntry(Header(name, TarEntryType.Directory, File.GetUnixFileMode(path)));
            foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
                AddTree(tar, root, Combine(name, GetFileName(child)));
        }
        else
        {
            using var file = File.OpenRead(path);
            var entry = Header(name, TarEntryType.RegularFile, File.GetUnixFileMode(path));
            entry.DataStream = file;
            tar.WriteEntry(entry);
        }
    }

    private static void Sources(string source, string destination, string script)
    {
        using var tar = new TarWriter(File.Create(destination), TarEntryFormat.Gnu);
        foreach (var original in Entries(source))
        {
            if (original.EntryType == TarEntryType.GlobalExtendedAttributes) continue;
            int slash = original.Name.IndexOf('/');
            if (slash < 0 || slash == original.Name.Length - 1) continue;
            var name = original.Name[(slash + 1)..];
            Require(!IsPathRooted(name) && !name.Split('/').Contains(".."), "Unsafe archive member " + name);
            var type = Regular(original) ? TarEntryType.RegularFile : original.EntryType;
            string? link = type switch
            {
                TarEntryType.HardLink => original.LinkName.Split('/', 2)[1],
                TarEntryType.SymbolicLink => original.LinkName,
                _ => null
            };
            var entry = Header(name, type, original.Mode, link);
            if (Regular(original)) entry.DataStream = original.DataStream;
            tar.WriteEntry(entry);
        }
        void Add(string name, byte[] data)
        {
            using var memory = new MemoryStream(data);
            var entry = Header(name, TarEntryType.RegularFile, (UnixFileMode)420);
            entry.DataStream = memory;
            tar.WriteEntry(entry);
        }
        Add("build-native.sh", Encoding.UTF8.GetBytes(script));
        Add("identitymodel.patch", File.ReadAllBytes(Combine(Here, "patches/identitymodel-file-version.patch")));
    }

    private static void CaptureNative(string output)
    {
        using var tar = new TarWriter(File.Create(output), TarEntryFormat.Gnu);
        foreach (var name in new[] { "usr", "bin", "lib", "sbin", "etc/alternatives", "etc/ld.so.conf", "etc/ld.so.conf.d",
            "etc/ld.so.cache", "etc/os-release", "etc/ssl/certs", "etc/ssl/openssl.cnf", "etc/passwd", "etc/group", "etc/nsswitch.conf" })
            AddTree(tar, "/", name);
        if (Directory.Exists("/lib64")) AddTree(tar, "/", "lib64");
        foreach (var name in new[] { "source", "proc", "dev", "tmp" })
            tar.WriteEntry(Header(name, TarEntryType.Directory, (UnixFileMode)493));
    }

    private static void SmokeProject(string root, JsonNode release)
    {
        var sdk = release["sdkVersion"]!.ToString();
        var framework = "net" + sdk.Split('.')[0] + ".0";
        File.WriteAllText(Combine(root, "Driver.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><Nullable>enable</Nullable></PropertyGroup></Project>
            """);
        File.WriteAllText(Combine(root, "App.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>{framework}</TargetFramework><OutputType>Exe</OutputType><UseAppHost>false</UseAppHost><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include="App.cs" /></ItemGroup></Project>
            """);
        File.WriteAllText(Combine(root, "App.cs"), $"""
            System.Console.WriteLine("SDK_FROM_SOURCE="+System.Environment.Version); return System.Environment.Version.ToString()=="{release["runtimeVersion"]}" ? 0 : 1;
            """);
        Write(Combine(root, "app-contract.json"), new
        {
            Version = 1, Entry = "App.csproj", SdkVersion = sdk, Properties = new { Configuration = "Release" },
            SharedInputs = Array.Empty<string>(), Projects = new Dictionary<string, object>
            {
                ["App.csproj"] = new { Inputs = new[] { "App.csproj", "App.cs" },
                    OutputDirectories = new[] { "bin/Release/" + framework, "obj/Release/" + framework } }
            }
        });
    }

    private void Prepare(Options options, string? hostPlatform = null)
    {
        var arch = options.Value("architecture") ?? "arm64";
        Require(arch is "arm64" or "x64", "Unsupported architecture");
        var native = options.Value("native-tools");
        var nativeHash = options.Value("native-tools-sha256");
        var sandbox = options.Value("sandbox");
        var sandboxHash = options.Value("sandbox-sha256");
        var systemBwrap = options.Flag("system-bwrap");
        var fullDiagnostics = options.Flag("full-diagnostics");
        var managedOnly = options.Flag("managed-only");
        var sdkZstd = options.Flag("sdk-zstd");
        var pin = Read(options.Value("pin") ?? Combine(Here, "pin.json"));
        var paths = options.Paths(3);
        var source = paths[0];
        var baseline = paths[1];
        var root = paths[2];
        var platform = "linux-" + arch;
        foreach (var (path, hash) in new[] { (native, nativeHash), (sandbox, sandboxHash) })
            Require(path == null ? hash == null : hash != null && Digest(path) == hash, "Explicit inputs require matching SHA256");
        Require(arch != "x64" || (native != null && sandbox != null), "x64 preparation requires declared native tools and sandbox inputs");
        Require(pin["supportedArchitectures"] is not JsonArray allowed || allowed.Any(x => (string?)x == arch),
            "Source SDK pin architecture mismatch");
        var machine = arch == "arm64" ? Architecture.Arm64 : Architecture.X64;
        Require(hostPlatform != null ? hostPlatform == platform : OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == machine,
            "Source SDK preparation requires native " + platform);
        var sourceArchiveSha256 = Digest(source);
        Require(sourceArchiveSha256 == (string?)pin["sourceArchive"]!["sha256"], "Source archive digest mismatch");
        var dotnet = Combine(baseline, ".dotnet/dotnet");
        VerifyHost(dotnet, arch);
        var bootstrapSdkVersion = Run("/tmp", ["--version"], executable: dotnet, environment: new() { ["DOTNET_ROOT"] = GetDirectoryName(dotnet)! }).Output.Trim();
        Require(bootstrapSdkVersion == (string?)pin["bootstrapSdkVersion"], "Unexpected bootstrap SDK " + bootstrapSdkVersion);
        var bootstrap = Combine(baseline, BootstrapPath);
        if (pin["portableBootstrap"] is { } portable)
            Require(BootstrapIdentity(bootstrap) == (string?)portable["inventorySha256"], "Portable bootstrap archive identity mismatch");
        Fresh(root);
        Declarations(root, Rules, arch, pin, systemBwrap, sdkZstd, managedOnly);
        if (native == null) CaptureNative(Combine(root, "native.tar"));
        else File.Copy(native, Combine(root, "native.tar"));
        File.Copy(sandbox ?? "/usr/bin/bwrap", Combine(root, "bwrap"));
        using (var tar = new TarWriter(File.Create(Combine(root, "bootstrap.tar")), TarEntryFormat.Gnu))
        {
            AddTree(tar, baseline, ".dotnet");
            AddTree(tar, baseline, BootstrapPath);
        }
        Sources(source, Combine(root, "sources.tar"), BuildScript(arch, pin, fullDiagnostics));
        File.Copy(Combine(Rules, "msbuild/source_sdk/source_action.bzl"), Combine(root, "source_action.bzl"));
        File.Copy(Combine(Rules, "msbuild/source_native/NativeBuild.cs.txt"), Combine(root, "Driver.cs"));
        SmokeProject(root, pin["releaseManifest"]!);
        var inputs = new[] { "sources.tar", "bootstrap.tar", "native.tar", "bwrap" }.ToDictionary(name => name,
            name => new { sha256 = Digest(Combine(root, name)), bytes = new FileInfo(Combine(root, name)).Length });
        Require(native == null || inputs["native.tar"].sha256 == nativeHash, "Native tools changed while staging");
        Require(sandbox == null || inputs["bwrap"].sha256 == sandboxHash, "Sandbox changed while staging");
        var report = JsonSerializer.SerializeToNode(new
        {
            platform, systemBwrap, fullDiagnostics, sdkZstd, managedOnly,
            nativeToolsSource = native == null ? "captured-environment" : "declared-archive",
            nativeEnvironmentSha256 = Digest(NativeEnvironment), sourceRevision = pin["sourceRevision"], sourceArchiveSha256,
            bootstrapArtifactsSha256 = Digest(bootstrap), bootstrapSdkVersion, inputs,
            nativePackages = native == null ? Run("/", ["-W"], executable: "dpkg-query").Lines : null
        })!.AsObject();
        Write(Combine(root, "acquisition.json"), report);
        report.Remove("nativePackages");
        Console.WriteLine(report.ToJsonString(Format));
    }
}
