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

        var x64 = Combine(root, "x64");
        Reject(() => Prepare(new([x64, "--architecture=other"])), "Unsupported architecture");
        Prepare(new([x64, "--architecture=x64"]));
        CheckSyntax(x64);
        var x64Module = File.ReadAllText(Combine(x64, "MODULE.bazel"));
        var x64Build = File.ReadAllText(Combine(x64, "BUILD.bazel"));
        Require((string?)Read(Combine(x64, "acquisition.json"))["platform"] == "linux-x64" &&
            x64Module.Contains("platforms=[\"linux-x64\"]") && x64Module.Contains(":source_build_x64_platform") &&
            x64Build.Contains("rid=\"linux-x64\"") && x64Build.Contains("Microsoft.NETCore.App.Host.debian.13-x64") &&
            !x64Build.Contains("arm64"), "x64 SDK declaration and pack inventory");

        // Bazel's sdk_declarations tests expand the copied macro. These controls
        // cover preparation's serialization and staging at their own boundary.
        foreach (var (managed, zstd) in new[] { (false, false), (false, true), (true, true) })
        {
            var path = Combine(root, "declarations-" + managed + "-" + zstd);
            Fresh(path);
            Declarations(path, "/rules path \"quoted\"", release["releaseManifest"]!, managed, zstd, "arm64");
            CheckSyntax(path);
            var module = File.ReadAllText(Combine(path, "MODULE.bazel"));
            Require(module.Contains("dotnet.sdk(source=True,name=\"producer\",version=\"11.0.101\",platforms=[\"linux-arm64\"])") &&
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
            Require(module.Contains("""bazel_dep(name="zstd",version="1.5.7.bcr.3")""") == zstd &&
                !module.Contains("rules_python") && !File.Exists(Combine(path, "sdk_zstd.py")),
                "Optional compressor declaration");
        }
    }
}
