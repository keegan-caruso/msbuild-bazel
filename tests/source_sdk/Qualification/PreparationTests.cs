internal sealed partial class Qualification
{
    private static void TestPreparation(string root)
    {
        void CheckSyntax(string directory)
        {
            if (Environment.GetEnvironmentVariable("BUILDIFIER") is { Length: > 0 } formatter)
                foreach (var file in new[] { "MODULE.bazel", "BUILD.bazel" })
                    new Qualification().Run(directory, ["-mode=print", file], executable: formatter);
        }

        var release = Read(Release11);
        var inventory = Read(Combine(Here, "sdk-layout-linux-arm64-11.json"));
        var packs = inventory["packNames"]!.Deserialize<string[]>()!;
        Require(packs.ToHashSet().SetEquals([
            "Microsoft.AspNetCore.App.Ref", "Microsoft.AspNetCore.App.Runtime.debian.13-arm64",
            "Microsoft.NETCore.App.Host.debian.13-arm64", "Microsoft.NETCore.App.Ref",
            "Microsoft.NETCore.App.Runtime.NativeAOT.debian.13-arm64", "Microsoft.NETCore.App.Runtime.debian.13-arm64",
            "runtime.debian.13-arm64.Microsoft.DotNet.ILCompiler"
        ]), "Debian SDK pack inventory");
        var aot = packs.Where(name => name.Contains(".NativeAOT.") || name.EndsWith(".ILCompiler", StringComparison.Ordinal)).ToArray();
        Require(aot.SequenceEqual(["Microsoft.NETCore.App.Runtime.NativeAOT.debian.13-arm64", "runtime.debian.13-arm64.Microsoft.DotNet.ILCompiler"]),
            "AOT pack inventory");

        var uncompressed = Combine(root, "default");
        Prepare(new([uncompressed]));
        CheckSyntax(uncompressed);
        Reject(() => Prepare(new([uncompressed])), "Expected a new directory");
        var receipt = Read(Combine(uncompressed, "acquisition.json"));
        Require((string?)receipt["platform"] == "linux-arm64" && JsonNode.DeepEquals(receipt["sourceRevision"], release["sourceRevision"]) &&
            JsonNode.DeepEquals(receipt["sourceArchiveSha256"], release["sourceArchive"]!["sha256"]) &&
            !(bool)receipt["sdkZstd"]! && !(bool)receipt["managedOnly"]!, "Source identity");
        var contract = Read(Combine(uncompressed, "app-contract.json"));
        Require((string?)contract["SdkVersion"] == "11.0.101" && (string?)contract["Entry"] == "App.csproj" &&
            contract["Projects"]!["App.csproj"]!["Inputs"]!.Deserialize<string[]>()!.SequenceEqual(["App.csproj", "App.cs"]) &&
            File.ReadAllText(Combine(uncompressed, "App.cs")).Contains("11.0.1") &&
            File.ReadAllText(Combine(uncompressed, "App.csproj")).Contains("<TargetFramework>net11.0</TargetFramework>"), "SDK smoke app");

        // Bazel's sdk_declarations tests expand the copied macro. These controls
        // cover preparation's serialization and staging at their own boundary.
        foreach (var (managed, zstd) in new[] { (false, false), (false, true), (true, true) })
        {
            var path = Combine(root, "declarations-" + managed + "-" + zstd);
            Fresh(path);
            Declarations(path, "/rules path \"quoted\"", release["releaseManifest"]!, managed, zstd);
            CheckSyntax(path);
            var module = File.ReadAllText(Combine(path, "MODULE.bazel"));
            Require(module.Contains("dotnet.source_sdk(name=\"producer\",version=\"11.0.101\",platforms=[\"linux-arm64\"])") &&
                module.Contains("path=\"/rules path \\\"quoted\\\"\"") &&
                module.Contains("register_execution_platforms(\"@rules_msbuild//msbuild/source_native:source_build_platform\")") &&
                module.Contains("\"//:produced_managed_registered\",\"//:produced_managed_native_runtime_registered\",\"//:produced_runtime_registered\""),
                "Registered toolchains");
            var build = File.ReadAllText(Combine(path, "BUILD.bazel"));
            Require(build.Contains("sdk_targets(sdk_version=\"11.0.101\",runtime_version=\"11.0.1\",") &&
                build.Contains($"managed_only={managed},zstd={zstd})") &&
                build.Contains("split_frameworks=True,sdk_version=\"11.0.101\"") &&
                build.Contains("sdk_files=" + Literal(inventory["files"]!)) &&
                build.Contains("sdk_directories=" + Literal(inventory["directories"]!)) &&
                build.Contains("pack_names=" + Literal(packs)) && build.Contains("native_aot_packs=" + Literal(aot)), "SDK declaration arguments");
            foreach (var file in new[] { "sdk_declarations.bzl", "runtime_strip.bzl" })
                Require(File.ReadAllText(Combine(path, file)) == File.ReadAllText(Combine(Here, file)), "Staged declaration " + file);
            Require(build.Contains("py_binary(name=\"zstd_tool\",srcs=[\"sdk_zstd.py\"],main=\"sdk_zstd.py\",python_version=\"3.15\")") == zstd &&
                module.Contains("python.toolchain(python_version=\"3.15\")") == zstd && File.Exists(Combine(path, "sdk_zstd.py")) == zstd,
                "Optional compressor declaration");
        }
    }
}
