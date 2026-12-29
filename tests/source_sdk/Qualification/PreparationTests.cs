using System.Formats.Tar;
using System.Text.RegularExpressions;

internal sealed partial class Qualification
{
    private static void TestCatalogs()
    {
        static Dictionary<string, JsonObject> Catalog(string file, string arch, int size)
        {
            var manifest = Read(file);
            var packages = manifest["packages"]!.AsArray().OfType<JsonObject>().ToDictionary(x => x["name"]!.ToString());
            Require((int)manifest["version"]! == 1 && packages.Count == size, file);
            foreach (var (name, package) in packages)
                Require(package.Select(x => x.Key).ToHashSet().SetEquals(["name", "version", "architecture", "sha256"]) &&
                    Regex.IsMatch(name, "^[a-z0-9][a-z0-9+.-]*$") && Regex.IsMatch(package["sha256"]!.ToString(), "^[0-9a-f]{64}$") &&
                    ((string?)package["architecture"] == arch || (string?)package["architecture"] == "all"), name);
            return packages;
        }

        var arm = Catalog(Combine(Rules, "msbuild/source_native/sdk-overlay.json"), "arm64", 17);
        var amd = Catalog(Combine(Here, "native_overlay/packages-amd64.json"), "amd64", 18);
        Require(amd.Keys.ToHashSet().SetEquals([.. arm.Keys, "libipt2"]) && arm.ContainsKey("file") && arm.ContainsKey("libbrotli-dev"),
            "Native overlay package set");
        foreach (var name in new[] { "lldb-18", "liblldb-18-dev" }) Require((string?)arm[name]["version"] == "1:18.1.8-20ubuntu8", name);
        foreach (var (name, package) in arm)
        {
            var peer = amd[name];
            bool shared = (string?)package["architecture"] == "all";
            Require(JsonNode.DeepEquals(package["version"], peer["version"]) && shared == ((string?)peer["architecture"] == "all") &&
                shared == JsonNode.DeepEquals(package["sha256"], peer["sha256"]), name);
        }
    }

    private static void TestPreparation(string root)
    {
        var runner = new Qualification();
        var release = Read(Release11);
        var legacy = Read(Combine(Here, "pin.json"));
        JsonNode Targets(string directory)
        {
            if (Environment.GetEnvironmentVariable("BUILDIFIER") is { Length: > 0 } formatter)
                foreach (var file in new[] { "MODULE.bazel", "BUILD.bazel" })
                    runner.Run(directory, ["-mode=print", file], executable: formatter);
            return JsonNode.Parse(runner.Run(Rules, [Combine(Here, "test_source_action_prepare.py"), directory], executable: Python).Output)!;
        }

        var old = Combine(root, "arm64");
        Fresh(old);
        Reject(() => Declarations(old, "/rules", "arm64", legacy, managed: true), "ARM64 SDK 11");
        var uncompressed = Combine(root, "default");
        Fresh(uncompressed);
        Declarations(uncompressed, "/rules", "arm64", legacy);
        Require(Digest(Combine(uncompressed, "MODULE.bazel")) == "b69941f714ce87b655b22c8985dcb6bbb060f3737d556b96f81f3a625e75c984", "Default module drift");
        Require(Targets(uncompressed)["zstd_tool"] == null, "Default SDK must not depend on Python");
        Declarations(old, "/rules", "arm64", legacy, zstd: true);
        var targets = Targets(old);
        var sdk = targets["sdk"]!;
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["rule"] = "source_sdk", ["sources"] = "sources.tar", ["bootstrap"] = "bootstrap.tar", ["native_tools"] = "native.tar",
            ["driver_sdk"] = "@controller//:sdk_host", ["driver_project"] = "Driver.csproj", ["driver_source"] = "Driver.cs", ["sandbox"] = "bwrap"
        }) Require((string?)sdk[key] == value, key);
        var graph = JsonNode.Parse("""
            {"rule":"msbuild_graph","runner":":runner","contract":"app-contract.json","srcs":["App.csproj","App.cs"],
            "project_outputs":{"App.csproj|net10.0":["bin/Release/net10.0","App.dll","Exe"]}}
            """);
        Require(JsonNode.DeepEquals(targets["graph"], graph) && (string?)targets["smoke"]!["graph"] == ":graph" &&
            (string?)targets["driver"]!["output_group"] == "driver" && (string?)targets["evidence"]!["output_group"] == "evidence" &&
            (string?)targets["produced"]!["runtime_identifier"] == "linux-arm64", "Legacy SDK graph");
        Require((string?)targets["sdk_zstd"]!["rule"] == "sdk_zstd" && (string?)targets["layout_zstd"]!["archive"] == ":sdk_zstd" &&
            (string?)targets["layout"]!["archive"] == ":sdk" && (string?)targets["sdk_zstd_provenance"]!["output_group"] == "provenance" &&
            (string?)targets["sdk_zstd"]!["compressor"] == ":zstd_tool" && (string?)targets["layout_zstd"]!["compressor"] == ":zstd_tool" &&
            (string?)targets["zstd_tool"]!["rule"] == "py_binary" && (string?)targets["zstd_tool"]!["python_version"] == "3.15" &&
            File.Exists(Combine(old, "sdk_zstd.py")), "Compressed SDK targets");

        foreach (var managed in new[] { false, true })
        {
            var path = Combine(root, managed ? "split" : "shared");
            Fresh(path);
            Declarations(path, "/rules path \"quoted\"", "arm64", release, managed: managed, zstd: true);
            var module = File.ReadAllText(Combine(path, "MODULE.bazel"));
            Require(module.Contains("path=\"/rules path \\\"quoted\\\"\"") &&
                module.Contains("\"//:produced_managed_registered\",\"//:produced_managed_native_runtime_registered\",\"//:produced_runtime_registered\""),
                "Registered toolchains");
            targets = Targets(path);
            Require((string?)targets["produced"]!["sdk_version"] == "11.0.101" && (string?)targets["produced"]!["runtime_version"] == "11.0.1" &&
                targets["graph"]!["project_outputs"]!["App.csproj|net11.0"] != null, "SDK 11 identity");
            Require((string?)targets["smoke"]!["runtime_host"] == ":stripped_console_runtime" &&
                (string?)targets["stripped_console_runtime"]!["runtime"] == ":console_runtime" && (bool)targets["layout"]!["split_frameworks"]! &&
                (string?)targets["core_files"]!["output_group"] == "core_runtime" && (string?)targets["managed_layout"]!["output_group"] == "managed",
                "SDK 11 runtime");
            Require(targets["layout"]!["native_aot_packs"]!.Deserialize<string[]>()!.SequenceEqual(
                ["Microsoft.NETCore.App.Runtime.NativeAOT.ubuntu.26.04-arm64", "runtime.ubuntu.26.04-arm64.Microsoft.DotNet.ILCompiler"]),
                "AOT pack inventory");
            Require((string?)targets["produced"]!["files"]![0] == (managed ? ":full_layout" : ":layout") &&
                (string?)targets["produced_managed"]!["files"]![0] == ":managed_layout" && (bool)targets["produced_managed"]!["share_native_runtime"]!,
                "Managed and full registrations");
            if (managed)
                Require((bool)targets["layout"]!["managed_only"]! && (string?)targets["managed_layout"]!["srcs"]![0] == ":layout" &&
                    (string?)targets["produced_managed"]!["dotnet"] == ":dotnet" && (string?)targets["produced"]!["dotnet"] == ":full_dotnet" &&
                    (string?)targets["full_layout"]!["archive"] == ":sdk" && targets["full_layout"]!["managed_only"] == null &&
                    targets["layout_zstd"]!["managed_only"] == null, "Full extraction must stay available");
        }

        var compact = runner.BuildScript("arm64", release, false);
        var full = runner.BuildScript("arm64", release, true);
        Require(compact.Split("mkdir evidence")[0] == full.Split("tar --sort=name")[0] &&
            compact.Contains("--arch arm64 --official-build-id 20261119.4") &&
            compact.Contains("--source-version d203efbcc95e6e682202de9bfe890a1bfd20a3f9") &&
            compact.Contains("export TAR_OPTIONS=--no-same-owner") && !compact.Contains("patch -p1") &&
            compact.Contains("tail -120 build.log") && compact.Contains("grep -R -m2 \"error NU\"") &&
            compact.Contains("tail -100 preparation.log") && full.Contains("sdk-info.txt artifacts/log"), "Build identity or diagnostics");
        foreach (var script in new[] { compact, full }) runner.Run(root, ["-n", "-c", script], executable: "bash");
        File.WriteAllText(Combine(root, "build.log"), new string('b', 200000));
        File.WriteAllText(Combine(root, "preparation.log"), new string('p', 100000));
        File.WriteAllText(Combine(root, "build.time"), "time");
        File.WriteAllText(Combine(root, "sdk-info.txt"), "sdk");
        runner.Run(root, ["-c", compact[compact.IndexOf("mkdir evidence", StringComparison.Ordinal)..].Split("tar --sort=name")[0]], executable: "bash");
        Require(File.ReadAllText(Combine(root, "evidence/preparation.log")) == new string('p', 65536) &&
            File.ReadAllText(Combine(root, "evidence/build.log")) == new string('b', 65536) &&
            File.ReadAllText(Combine(root, "evidence/build.time")) == "time" && File.ReadAllText(Combine(root, "evidence/sdk-info.txt")) == "sdk",
            "Compact diagnostics");

        var x64 = TestStaging(root, legacy);
        targets = Targets(x64);
        string declaration = File.ReadAllText(Combine(x64, "MODULE.bazel"));
        Require(declaration.Contains("dotnet.sdk(name=\"controller\",version=\"10.0.400\",platforms=[\"linux-x64\"]") &&
            declaration.Contains("sdk-10.0.400.metadata.json") && !declaration.Contains("arm64") && targets["stripped_console_runtime"] == null &&
            targets["sdk"]!["exec_compatible_with"]!.Deserialize<string[]>()!.Contains("@platforms//cpu:x86_64") &&
            (bool)targets["sdk"]!["system_bwrap"]! && (string?)targets["produced"]!["runtime_identifier"] == "linux-x64", "x64 constraints");
    }

    private static string TestStaging(string root, JsonNode legacy)
    {
        var baseline = Combine(root, "baseline");
        var host = Combine(baseline, ".dotnet/dotnet");
        Directory.CreateDirectory(GetDirectoryName(host)!);
        foreach (var arch in new[] { "arm64", "x64" })
        {
            byte[] header = new byte[20];
            "\u007fELF\u0002\u0001"u8.CopyTo(header);
            header[18] = (byte)(arch == "arm64" ? 183 : 62);
            File.WriteAllBytes(host, header);
            VerifyHost(host, arch);
            Reject(() => VerifyHost(host, arch == "arm64" ? "x64" : "arm64"), "architecture mismatch");
        }

        var bootstrap = Combine(baseline, BootstrapPath);
        FixtureArchive(bootstrap, ("package.nupkg", "original"));
        var identity = BootstrapIdentity(bootstrap);
        FixtureArchive(bootstrap, ("package.nupkg", "original"));
        Require(BootstrapIdentity(bootstrap) == identity, "Bootstrap metadata");
        FixtureArchive(bootstrap, ("package.nupkg", "changed!"));
        Require(BootstrapIdentity(bootstrap) != identity, "Bootstrap digest");

        var stage = Combine(root, "x64");
        var archive = Combine(root, "vmr.tar.gz");
        var longName = "src/" + new string('x', 150) + ".cs";
        FixtureArchive(archive, ("vmr/" + longName, "code"));
        legacy["sourceArchive"]!["sha256"] = Digest(archive);
        var pin = Combine(root, "synthetic.json");
        Write(pin, legacy);
        var suite = new Qualification
        {
            simulate = start => start.FileName == host ? new(0, legacy["bootstrapSdkVersion"]!.ToString()) : Execute(start, 30)
        };
        void Stage(params string[] args) => suite.Prepare(new([archive, baseline, stage, "--architecture=x64", .. args]), "linux-x64");
        Reject(() => Stage(), "declared native tools");
        Reject(() => Stage("--native-tools=" + archive, "--native-tools-sha256=invalid"), "matching SHA256");
        string[] flags = ["--native-tools=" + archive, "--native-tools-sha256=" + Digest(archive), "--sandbox=" + host,
            "--sandbox-sha256=" + Digest(host), "--system-bwrap"];
        Reject(() => Stage([.. flags, "--pin=" + Release11]), "pin architecture mismatch");
        Require(!Directory.Exists(stage), "Staged invalid input");
        Stage([.. flags, "--pin=" + pin]);
        var sources = Combine(stage, "sources.tar");
        var receipt = Read(Combine(stage, "acquisition.json"));
        Require((string?)receipt["inputs"]!["sources.tar"]!["sha256"] == Digest(sources) &&
            (string?)receipt["inputs"]!["bootstrap.tar"]!["sha256"] == Digest(Combine(stage, "bootstrap.tar")), "Acquisition inputs");
        using var tar = new TarReader(File.OpenRead(sources));
        var entry = tar.GetNextEntry()!;
        Require(entry.Name == longName && entry.Uid == 0 && entry.ModificationTime.ToUnixTimeSeconds() == 315532800 &&
            new StreamReader(entry.DataStream!).ReadToEnd() == "code", "Stale PAX metadata");
        var script = new StreamReader(tar.GetNextEntry()!.DataStream!).ReadToEnd();
        Require(script.Contains("--arch x64 --official-build-id 20251023.11 --branding rtm") &&
            script.Contains("patch -p1") && script.Contains("getent passwd") && script.Contains("x86_64") &&
            script.Contains("test \"$" + "{#archives[@]}\" = 1"), "x64 build script");
        return stage;
    }
}
