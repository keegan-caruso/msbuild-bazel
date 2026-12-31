internal sealed partial class Qualification
{
    private static void TestPreparation(string root)
    {
        var runner = new Qualification();
        var release = Read(Release11);
        JsonNode Targets(string directory)
        {
            if (Environment.GetEnvironmentVariable("BUILDIFIER") is { Length: > 0 } formatter)
                foreach (var file in new[] { "MODULE.bazel", "BUILD.bazel" })
                    runner.Run(directory, ["-mode=print", file], executable: formatter);
            return JsonNode.Parse(runner.Run(Rules, [Combine(Here, "test_source_action_prepare.py"), directory], executable: Python).Output)!;
        }

        var uncompressed = Combine(root, "default");
        Prepare(new([uncompressed]));
        Reject(() => Prepare(new([uncompressed])), "Expected a new directory");
        var receipt = Read(Combine(uncompressed, "acquisition.json"));
        Require((string?)receipt["platform"] == "linux-arm64" && JsonNode.DeepEquals(receipt["sourceRevision"], release["sourceRevision"]) &&
            JsonNode.DeepEquals(receipt["sourceArchiveSha256"], release["sourceArchive"]!["sha256"]), "Source identity");
        var targets = Targets(uncompressed);
        Require(targets["zstd_tool"] == null && (string?)targets["sdk"]!["actual"] == "@producer//:archive" &&
            (string?)targets["driver"]!["actual"] == "@producer//:driver" &&
            (string?)targets["evidence"]!["srcs"]![0] == "@producer//:layout" &&
            (string?)targets["evidence"]!["output_group"] == "profile", "Public SDK producer");
        Require((string?)targets["smoke"]!["graph"] == ":graph" && (string?)targets["graph"]!["contract"] == "app-contract.json" &&
            (string?)Read(Combine(uncompressed, "app-contract.json"))["SdkVersion"] == "11.0.101" &&
            File.ReadAllText(Combine(uncompressed, "App.cs")).Contains("11.0.1"), "SDK smoke app");

        foreach (var managed in new[] { false, true })
        {
            var path = Combine(root, managed ? "split" : "shared");
            Fresh(path);
            Declarations(path, "/rules path \"quoted\"", release["releaseManifest"]!, managed, zstd: true);
            var module = File.ReadAllText(Combine(path, "MODULE.bazel"));
            Require(module.Contains("dotnet.source_sdk(name=\"producer\",version=\"11.0.101\",platforms=[\"linux-arm64\"])") &&
                module.Contains("path=\"/rules path \\\"quoted\\\"\"") &&
                module.Contains("\"//:produced_managed_registered\",\"//:produced_managed_native_runtime_registered\",\"//:produced_runtime_registered\""),
                "Registered toolchains");
            targets = Targets(path);
            foreach (var target in targets.AsObject().Select(pair => pair.Value!).Where(target => (string?)target["rule"] == "sdk_layout"))
                Require((string?)target["controller"] == "@producer//:controller" &&
                    target["exec_compatible_with"]!.Deserialize<string[]>()!.SequenceEqual(["@platforms//os:linux", "@platforms//cpu:aarch64"]),
                    "SDK extraction must run on the controller platform");
            Require((string?)targets["produced"]!["sdk_version"] == "11.0.101" && (string?)targets["produced"]!["runtime_version"] == "11.0.1" &&
                targets["graph"]!["project_outputs"]!["App.csproj|net11.0"] != null, "SDK 11 identity");
            Require((string?)targets["smoke"]!["runtime_host"] == ":stripped_console_runtime" &&
                (string?)targets["stripped_console_runtime"]!["runtime"] == ":console_runtime" && (bool)targets["layout"]!["split_frameworks"]! &&
                (string?)targets["core_files"]!["output_group"] == "core_runtime" && (string?)targets["managed_layout"]!["output_group"] == "managed",
                "SDK 11 runtime");
            Require(targets["layout"]!["pack_names"]!.Deserialize<string[]>()!.ToHashSet().SetEquals([
                "Microsoft.AspNetCore.App.Ref", "Microsoft.AspNetCore.App.Runtime.debian.13-arm64",
                "Microsoft.NETCore.App.Host.debian.13-arm64", "Microsoft.NETCore.App.Ref",
                "Microsoft.NETCore.App.Runtime.NativeAOT.debian.13-arm64", "Microsoft.NETCore.App.Runtime.debian.13-arm64",
                "runtime.debian.13-arm64.Microsoft.DotNet.ILCompiler"
            ]), "Debian SDK pack inventory");
            Require(targets["layout"]!["native_aot_packs"]!.Deserialize<string[]>()!.SequenceEqual(
                ["Microsoft.NETCore.App.Runtime.NativeAOT.debian.13-arm64", "runtime.debian.13-arm64.Microsoft.DotNet.ILCompiler"]),
                "AOT pack inventory");
            Require((string?)targets["produced"]!["files"]![0] == (managed ? ":full_layout" : ":layout") &&
                (string?)targets["produced_managed"]!["files"]![0] == ":managed_layout" && (bool)targets["produced_managed"]!["share_native_runtime"]!,
                "Managed and full registrations");
            Require((string?)targets["sdk_zstd"]!["rule"] == "sdk_zstd" && (string?)targets["layout_zstd"]!["archive"] == ":sdk_zstd" &&
                (string?)targets["layout"]!["archive"] == ":sdk" && (string?)targets["sdk_zstd_provenance"]!["output_group"] == "provenance" &&
                (string?)targets["sdk_zstd"]!["compressor"] == ":zstd_tool" && (string?)targets["layout_zstd"]!["compressor"] == ":zstd_tool" &&
                (string?)targets["zstd_tool"]!["rule"] == "py_binary" && (string?)targets["zstd_tool"]!["python_version"] == "3.15" &&
                File.Exists(Combine(path, "sdk_zstd.py")), "Compressed SDK targets");
            if (managed)
                Require((bool)targets["layout"]!["managed_only"]! && (string?)targets["managed_layout"]!["srcs"]![0] == ":layout" &&
                    (string?)targets["produced_managed"]!["dotnet"] == ":dotnet" && (string?)targets["produced"]!["dotnet"] == ":full_dotnet" &&
                    (string?)targets["full_layout"]!["archive"] == ":sdk" && targets["full_layout"]!["managed_only"] == null &&
                    targets["layout_zstd"]!["managed_only"] == null, "Full extraction must stay available");
        }
    }
}
