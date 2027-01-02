using System.Formats.Tar;
using System.IO.Compression;

internal sealed partial class Scenario
{
    // Keep registry resolution warm within each fixture. Unique metadata URLs
    // give each declaration fresh extension facts, even for the same version.
    public void SdkRepository()
    {
        WindowsArchives();
        RestoreFixture();
        SdkExtension();
        RestoreFixture();
        RuntimeRepository();
        RestoreFixture();
        SdkPublication();
    }

    private void SdkPublication()
    {
        // The test server exposes immutable blobs without a file extension.
        // These tiny layout markers are never executed.
        const string sdk = "11.0.101", runtime = "11.0.1", rid = "linux-x64";
        var store = Scratch + "/published";
        using var feed = CacheServer.Local(store, 1L << 20);
        JsonObject Publish(string id)
        {
            var path = Path.Combine(Scratch, id + ".tar.gz");
            WriteTarGz(path, TarEntryFormat.Gnu, [("dotnet", id, true), ($"sdk/{sdk}/version.txt", sdk, false),
                ($"shared/Microsoft.NETCore.App/{runtime}/version.txt", runtime, false)]);
            var digest = Hash(path);
            Copy(path, Path.Combine(store, "cas", digest));
            var sha = Convert.ToHexStringLower(SHA512.HashData(File.ReadAllBytes(path)));
            var file = ReleaseFile(rid, $"dotnet-sdk-{sdk}-{rid}.tar.gz", $"{feed.Url}/cas/{digest}", sha);
            return ReleaseMetadata(SyntheticRelease("sdk", sdk, new JsonArray(file), runtime));
        }
        var first = Publish("stable");
        var second = Publish("candidate");
        Save("stable.json", first);
        Save("next.json", second);
        Write("global.json", """{"sdk":{"version":"11.0.101","rollForward":"disable"}}""");
        Write(ModuleFile, "bazel_dep(name=\"platforms\", version=\"1.1.0\")\n" + SdkExtensionModule + """
            dotnet.sdk(name="producer", version="11.0.101", platforms=["linux-x64"], source=True, register=False)
            dotnet.sdk(name="preview", version="11.0.101", platforms=["linux-x64"], releases_json="//:next.json", register=False)
            dotnet.sdk(global_json="//:global.json", platforms=["linux-x64"], releases_json="//:stable.json")
            use_repo(dotnet, "producer", "preview", "dotnet_toolchains")
            """);
        Write("identity.bzl", """
            _sdk = "@rules_msbuild//msbuild:toolchain_type"
            _runtime = "@rules_msbuild//msbuild:runtime_toolchain_type"
            def _impl(ctx):
                host = ctx.toolchains[_runtime].runtime.runfiles_host.dotnet
                if "dotnet_linux_x64" not in host.path:
                    fail("unexpected runtime: " + host.path)
                out = ctx.actions.declare_file(ctx.label.name + ".txt")
                ctx.actions.write(out, ctx.toolchains[_sdk].dotnet.path)
                return [DefaultInfo(files = depset([out]))]
            identity = rule(implementation = _impl, toolchains = [_sdk, _runtime])
            """);
        Write(BuildFile, """
            load(":identity.bzl", "identity")
            exports_files(["global.json", "stable.json", "next.json"])
            platform(name="linux", constraint_values=["@platforms//os:linux", "@platforms//cpu:x86_64"])
            identity(name="selected")
            """);
        string[] request = ["build", "//:selected", "--extra_execution_platforms=//:linux", "--platforms=//:linux"];
        void Verify(string marker, params string[] flags)
        {
            Bazel([.. request, .. flags]);
            var root = BazelStdout("info", "execution_root").Trim();
            Check(Read(Path.Combine(root, Read("bazel-bin/selected.txt"))) == marker, "Wrong SDK selected");
            Check(!Directory.EnumerateDirectories(Path.Combine(OutputBase, "external"), "*+producer_inputs").Any(),
                "Ordinary builds fetched source inputs");
        }

        var hub = BazelStdout("query", "@dotnet_toolchains//:all", "--output=build");
        Check(!hub.Contains("producer") && !hub.Contains("preview"), hub);
        Verify("stable");
        Verify("candidate", "--extra_toolchains=@preview//:sdk_linux_x64");
        Verify("stable");
        Check(feed.Counts.GetValueOrDefault("GET200") >= 2, "Expected both archives over HTTP");

        // A new pin for the same version takes effect even with frozen lockfile facts.
        Save("stable.json", second);
        Shutdown();
        OutputBase = Path.Combine(Scratch, "fresh-consumer");
        Verify("candidate", StrictLock);
        second["releases"]![0]!["sdk"]!["files"]![0]!["hash"] = new string('0', 128);
        Save("stable.json", second);
        Contains(Fails(request), "Checksum");
        Replace(ModuleFile, "releases_json=\"//:stable.json\"", "source=True, releases_json=\"//:stable.json\"");
        Contains(Fails(request), "cannot be combined");
    }

    public void SdkExtension()
    {
        Write(BuildFile, "exports_files([\"global.json\"])\n");
        var step = 0;

        void CheckCase(
            string declaration = "global_json=\"//:global.json\"",
            string? contents = null,
            string? error = null,
            string metadataVersion = "10.0.400",
            string metadataRuntime = "10.0.11",
            params string[] options)
        {
            step++;
            Write("global.json", contents ?? """{"sdk":{"version":"10.0.400"}}""");
            var files = new JsonArray();
            foreach (var rid in new[] { "linux-arm64", "linux-x64", "osx-arm64", "osx-x64" })
                files.Add(ReleaseFile(rid, $"dotnet-sdk-{rid}.tar.gz", "https://example.invalid/sdk.tar.gz", new string('0', 128)));
            var metadataPath = $"sdk-{step}.json";
            Save(metadataPath, ReleaseMetadata(SyntheticRelease("sdk", metadataVersion, files, metadataRuntime)));
            Write(ModuleFile, SdkExtensionModule + ModuleBuilder.Register("sdk", "dotnet", declaration, metadataPath));
            string[] args = ["query", "@dotnet//:all", ..options];
            if (error != null)
            {
                Contains(Fails(args), error);
            }
            else
            {
                var output = Bazel(args);
                Contains(output, "sdk_linux_arm64");
                Contains(output, "runtime_osx_arm64");
                Contains(output, "@dotnet//:apphost_osx_arm64");
                Contains(output, "@dotnet//:sdk_host");
            }
        }

        CheckCase("version=\"11.0.100\"", metadataVersion: "11.0.100", metadataRuntime: "11.0.0");
        Append(ModuleFile, "dotnet.sdk(source=True,name=\"dotnet_linux_arm64\",version=\"11.0.101\")\n");
        Contains(Fails("query", "@dotnet//:all"), "Duplicate SDK/runtime repository name: dotnet_linux_arm64");
        CheckCase("version=\"10.0.400\"");
        CheckCase();
        CheckCase("version=\"10.0.400\",global_json=\"//:global.json\"", error: "Specify exactly one");
        CheckCase("register=True", error: "Specify exactly one");
        CheckCase("version=\"11.0.101\",components=True", error: "require source = True");
        CheckCase("version=\"11.0.101\",runtime=\"standalone\"", error: "Remove metadata_urls");
        CheckCase("version=\"11.0.101\",releases_json=\"//:missing.json\"", error: "cannot be combined");
        // The first declaration cannot resolve. A later conflict must still fail before any reads.
        Write(ModuleFile, SdkExtensionModule + """
            dotnet.sdk(name="first", global_json="//:missing.json")
            dotnet.sdk(source=True, version="11.0.101", split_fsharp=True)
            use_repo(dotnet, "dotnet")
            """);
        Contains(Fails("query", "@dotnet//:all"), "split_fsharp requires components = True");
        CheckCase(options: ["--repo_env=RULES_MSBUILD_SDK_UPDATE=missing:request"], error: "root module: missing");
        CheckCase("version=\"10.0.400\"", options: ["--repo_env=RULES_MSBUILD_SDK_UPDATE=dotnet:request"],
            error: "edit the exact version pin");
        CheckCase(contents: """{"sdk":{"version":"10.0.400","rollForward":"disable"}}""",
            options: ["--repo_env=RULES_MSBUILD_SDK_UPDATE=dotnet:request"], error: "roll-forward is disabled");
        CheckCase("version=\"99.0.100\"", error: "Release metadata must identify exactly one SDK");
    }

    public void RuntimeRepository()
    {
        Write(BuildFile, "");
        var step = 0;

        void QueryCase(string declaration, string? error = null, string? digest = null, string version = "42.0.7")
        {
            step++;
            var archivePath = Path.GetFullPath($"runtime-{step}.tar.gz");
            WriteTarGz(archivePath, TarEntryFormat.Pax,
                [("dotnet", "#!/bin/sh\nexit 0\n", true), ($"shared/Microsoft.NETCore.App/{version}/marker", "", false)]);
            var hash = digest ?? Convert.ToHexStringLower(SHA512.HashData(File.ReadAllBytes(archivePath)));
            var metadataPath = $"runtime-{step}.json";
            var archive = ReleaseFile("linux-arm64", "dotnet-runtime-linux-arm64.tar.gz", SdkUri(archivePath), hash);
            Save(metadataPath, ReleaseMetadata(SyntheticRelease("runtime", "42.0.7", new JsonArray(archive))));
            var body = declaration.Replace("METADATA", JsonSerializer.Serialize(SdkUri(metadataPath)));
            Write(ModuleFile, SdkExtensionModule + body + "\nuse_repo(dotnet,\"runtime\")\n");
            string[] args = ["query", "deps(@runtime//:runtime)"];
            if (error != null) Contains(Fails(args), error);
            else Bazel(args);
        }

        const string core = "dotnet.runtime(name=\"runtime\",version=\"42.0.7\",platforms=[\"linux-arm64\"],metadata_urls=[METADATA])";
        QueryCase(core);
        QueryCase(core + "\n" + core.Replace("name=\"runtime\"", "name=\"runtime_linux_arm64\""),
            error: "Duplicate SDK/runtime repository name: runtime_linux_arm64");
        QueryCase(core, error: "Checksum", digest: new string('0', 128));
        QueryCase(core, error: "missing declared layout component", version: "42.0.6");
        QueryCase(core, error: "hash must be SHA-512 hex", digest: "");
        QueryCase(core.Replace("42.0.7", "42.0.8"), error: "Release metadata must identify exactly one runtime");
        QueryCase("dotnet.runtime(name=\"runtime\",version=\"10.0.0\",platforms=[\"unknown\"])",
            error: "Unsupported runtime platform");
        QueryCase("dotnet.runtime(name=\"runtime\",version=\"10.0.0\",kind=\"unknown\")", error: "kind");
        QueryCase("dotnet.runtime(name=\"runtime\",version=\"42.0.7\",kind=\"aspnetcore\",metadata_urls=[METADATA])",
            error: "Release metadata must identify exactly one aspnetcore");
    }

    public void WindowsArchives()
    {
        var step = 0;

        JsonObject MakeZipArchive(string name, Dictionary<string, byte[]> files)
        {
            var path = Path.GetFullPath($"{name}-{step}.zip");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                foreach (var (member, data) in files)
                {
                    var entry = zip.CreateEntry(member);
                    entry.ExternalAttributes = 0x81ed << 16; // 0o100755
                    using var stream = entry.Open();
                    stream.Write(data);
                }
            }
            return ReleaseFile("win-x64", name, SdkUri(path), Convert.ToHexStringLower(SHA512.HashData(File.ReadAllBytes(path))));
        }

        void WriteModule(string declaration)
        {
            Write(ModuleFile, "bazel_dep(name=\"platforms\",version=\"1.1.0\")\n" + SdkExtensionModule + declaration + "\nuse_repo(dotnet,\"downloaded\")\n");
            Write(BuildFile, "");
        }

        void WriteSdk(Dictionary<string, byte[]> files)
        {
            step++;
            var archive = MakeZipArchive("sdk", files);
            archive["name"] = "dotnet-sdk-win-x64.zip";
            var installer = archive.DeepClone().AsObject();
            installer["name"] = "dotnet-sdk-win-x64.exe";
            installer["url"] = "https://example.invalid/installer.exe";
            var metadataPath = $"releases-{step}.json";
            Save(metadataPath, ReleaseMetadata(SyntheticRelease("sdk", "11.0.100", new JsonArray(installer, archive), "11.0.0")));
            WriteModule($"dotnet.sdk(name=\"downloaded\",version=\"11.0.100\",platforms=[\"win-x64\"],metadata_urls=[{JsonSerializer.Serialize(SdkUri(metadataPath))}])");
        }

        // 1. Opt-in SDK zip stages dotnet.exe and a 600-entry spaced file list.
        var sdkFiles = new Dictionary<string, byte[]>
        {
            ["dotnet.exe"] = "inert Windows executable"u8.ToArray(),
            ["sdk/11.0.100/dotnet.dll"] = "sdk"u8.ToArray(),
            ["host/fxr/11.0.0/hostfxr.dll"] = "fxr"u8.ToArray(),
            ["shared/Microsoft.NETCore.App/11.0.0/coreclr.dll"] = "runtime"u8.ToArray(),
        };
        for (var i = 0; i < 600; i++)
            sdkFiles[$"sdk/11.0.100/space directory/{i}-reference-name.dll"] = "payload"u8.ToArray();
        WriteSdk(sdkFiles);
        Write("inspect.bzl", """
            load("@rules_msbuild//msbuild:defs.bzl", "MSBuildRuntimeInfo")
            def _inspect(ctx):
                runtime = ctx.attr.host[MSBuildRuntimeInfo]
                output = ctx.actions.declare_file(ctx.label.name + ".json")
                ctx.actions.write(output, json.encode({"entry_point": runtime.entry_point, "rid": runtime.runtime_identifier, "tree": runtime.directory.path}))
                return [DefaultInfo(files = depset([output], transitive = [runtime.files]))]
            inspect = rule(implementation = _inspect, attrs = {"host": attr.label()})
            """);
        Write(BuildFile, """
            load(":inspect.bzl", "inspect")
            platform(name="windows",constraint_values=["@platforms//os:windows","@platforms//cpu:x86_64"])
            inspect(name="inspect",host="@downloaded//:sdk_host")
            """);
        // Check the Windows-only archive facts before declaring a worker SDK.
        Bazel("query", "@downloaded//:dotnet", "--lockfile_mode=update");
        var lockText = Read(ModuleLock);
        Contains(lockText, "sdk-v1");
        Contains(lockText, "win-x64");
        Check(!lockText.Contains("linux-arm64", StringComparison.Ordinal), "Unexpected linux-arm64 in win-x64 lockfile");

        // The synthetic dotnet.exe is data. Build the staging tool with the
        // pinned execution SDK even when the worker is also Windows x64.
        var version = Json(Path.Combine(Rules, "global.json"))["sdk"]!["version"]!;
        Append(ModuleFile, $$"""
            dotnet.sdk(name="worker",version="{{version}}",platforms=["{{Rid}}"],register=False)
            use_repo(dotnet,"worker")

            """);
        var buildOut = Bazel("build", "//:inspect", "@downloaded//:dotnet", "--platforms=//:windows",
            $"--extra_toolchains=@worker//:sdk_{Rid.Replace('-', '_')}", "--lockfile_mode=update");
        Contains(buildOut, "Build completed successfully");
        var info = Json("bazel-bin/inspect.json");
        Check((string?)info["entry_point"] == "dotnet.exe", "Expected dotnet.exe entry point");
        Check((string?)info["rid"] == "win-x64", "Expected win-x64 RID");
        var execRoot = BazelStdout("info", "execution_root").Trim();
        var tree = Path.Combine(execRoot, info["tree"]!.GetValue<string>());
        foreach (var (name, data) in sdkFiles)
            Check(File.ReadAllBytes(Path.Combine(tree, name)).SequenceEqual(data), $"Mismatched payload for {name}");

        // Only ArtifactTools executes the downloaded SDK. Runtime projections stage target files.
        var projections = Bazel("query",
            """kind("sdk_runner rule|sdk_runtime rule", siblings(kind("sdk_runtime rule", deps(@downloaded//:runtime, 2))))""",
            "--output=build", "--lockfile_mode=update");
        Contains(projections, "//tools/ArtifactTools:ArtifactTools.csproj");
        Check(!projections.Contains("SourceTools", StringComparison.Ordinal), "Ordinary SDK declares a source-build helper");
        foreach (var (attribute, count) in new[] { ("exec_compatible_with", 1), ("target_compatible_with", 2) })
        {
            var constraints = projections.Split('\n').Where(line => line.TrimStart().StartsWith(attribute + " =", StringComparison.Ordinal)).ToArray();
            Check(constraints.Length == count, $"Unexpected {attribute} declarations in {projections}");
            foreach (var line in constraints)
            {
                Contains(line, "//os:windows");
                Contains(line, "//cpu:x86_64");
            }
        }

        // A transitive SDK sorts first by name, but both toolchains must
        // resolve to the root declaration without importing its repository.
        var pin = $"platforms=[\"win-x64\"],metadata_urls=[{JsonSerializer.Serialize(SdkUri("releases-1.json"))}]";
        Write("dependency/MODULE.bazel", $$"""
            module(name="dependency",version="1.0")
            bazel_dep(name="rules_msbuild",version="0.0.0")
            dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")
            dotnet.sdk(name="aaa",version="11.0.100",{{pin}})
            dev=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet",dev_dependency=True)
            dev.sdk(version="invalid")
            """);
        Write("global.json", """{"sdk":{"version":"11.0.100","rollForward":"disable"}}""");
        Write("automatic.bzl", """
            _sdk = "@rules_msbuild//msbuild:toolchain_type"
            _runtime = "@rules_msbuild//msbuild:runtime_toolchain_type"
            def _check(ctx):
                for file in [ctx.toolchains[_sdk].dotnet, ctx.toolchains[_runtime].runtime.directory]:
                    if "dotnet_win_x64" not in file.path:
                        fail("wrong SDK selected: " + file.path)
            automatic = rule(implementation = _check, toolchains = [_sdk, _runtime])
            """);
        Write(BuildFile, """
            load(":automatic.bzl", "automatic")
            exports_files(["global.json"])
            platform(name="windows",constraint_values=["@platforms//os:windows","@platforms//cpu:x86_64"])
            automatic(name="check")
            """);
        foreach (string selection in new[] { "global_json=\"//:global.json\"", "version=\"11.0.100\"" })
        {
            var module = "bazel_dep(name=\"platforms\",version=\"1.1.0\")\n" + SdkExtensionModule + $$"""
                bazel_dep(name="dependency",version="1.0")
                local_path_override(module_name="dependency",path="dependency")
                dotnet.sdk({{selection}},{{pin}})

                """;
            Write(ModuleFile, module);
            Bazel("build", "//:check", "--extra_execution_platforms=//:windows", "--platforms=//:windows");
            var tidy = Bazel("mod", "tidy");
            Check(!Read(ModuleFile).Contains("use_repo", StringComparison.Ordinal) &&
                !tidy.Contains("use_repo", StringComparison.Ordinal), tidy + Read(ModuleFile));
        }

        // 2. SDK zip requires dotnet.exe layout.
        WriteSdk(new Dictionary<string, byte[]>
        {
            ["dotnet"] = "wrong host name"u8.ToArray(),
            ["sdk/11.0.100/version.txt"] = "sdk"u8.ToArray(),
            ["shared/Microsoft.NETCore.App/11.0.0/version.txt"] = "runtime"u8.ToArray(),
        });
        Contains(Fails("query", "deps(@downloaded//:files)", "--lockfile_mode=update"),
            "SDK archive is missing declared layout component: dotnet.exe");

        // 3. CoreCLR and ASP.NET Core zip metadata selection.
        foreach (var kind in new[] { "coreclr", "aspnetcore" })
        {
            step++;
            var files = new Dictionary<string, byte[]>
            {
                ["dotnet.exe"] = "host"u8.ToArray(),
                ["shared/Microsoft.NETCore.App/11.0.0/coreclr.dll"] = "coreclr"u8.ToArray(),
            };
            if (kind == "aspnetcore")
                files["shared/Microsoft.AspNetCore.App/11.0.0/Microsoft.AspNetCore.App.deps.json"] = "{}"u8.ToArray();
            var archive = MakeZipArchive("runtime", files);
            var prefix = kind == "aspnetcore" ? "aspnetcore" : "dotnet";
            archive["name"] = $"{prefix}-runtime-win-x64.zip";
            var distracting = archive.DeepClone().AsObject();
            distracting["name"] = kind == "aspnetcore"
                ? "aspnetcore-runtime-composite-win-x64.zip"
                : "dotnet-apphost-pack-win-x64.zip";
            distracting["url"] = "https://example.invalid/other.zip";
            var component = kind == "aspnetcore" ? "aspnetcore-runtime" : "runtime";
            var metadataPath = $"releases-{step}.json";
            Save(metadataPath, ReleaseMetadata(SyntheticRelease(component, "11.0.0", new JsonArray(distracting, archive))));
            WriteModule($"dotnet.runtime(name=\"downloaded\",version=\"11.0.0\",kind={JsonSerializer.Serialize(kind)},platforms=[\"win-x64\"],metadata_urls=[{JsonSerializer.Serialize(SdkUri(metadataPath))}])");
            var queryOut = Bazel("query", "kind(\"msbuild_runtime\", deps(@downloaded//:runtime))",
                "--output=build", "--lockfile_mode=update");
            Contains(queryOut, "entry_point = \"dotnet.exe\"");
            Contains(queryOut, "runtime_identifier = \"win-x64\"");
        }
    }
}
