using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

internal sealed partial class Scenario
{
    private void SdkExtensionTests()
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
            {
                files.Add(new JsonObject
                {
                    ["rid"] = rid,
                    ["name"] = $"dotnet-sdk-{rid}.tar.gz",
                    ["url"] = "https://example.invalid/sdk.tar.gz",
                    ["hash"] = new string('0', 128),
                });
            }
            var metadataPath = $"releases-{step}.json";
            Save(metadataPath, new JsonObject
            {
                ["releases"] = new JsonArray(new JsonObject
                {
                    ["sdk"] = new JsonObject
                    {
                        ["version"] = metadataVersion,
                        ["runtime-version"] = metadataRuntime,
                        ["files"] = files,
                    },
                }),
            });
            var fullDeclaration = $"{declaration},metadata_urls=[{JsonSerializer.Serialize(SdkUri(metadataPath))}]";
            Write(ModuleFile, SdkExtension + $"dotnet.sdk(name=\"dotnet\",{fullDeclaration})\nuse_repo(dotnet,\"dotnet\")\n");
            string[] args = ["query", "@dotnet//:all", "--lockfile_mode=off", ..options];
            if (error != null)
            {
                Contains(Fails(args), error);
            }
            else
            {
                var output = Bazel(args);
                Contains(output, "sdk_linux_arm64");
                Contains(output, "runtime_osx_arm64");
                Contains(output, "@dotnet//:sdk_host");
            }
        }

        CheckCase("version=\"11.0.100\"", metadataVersion: "11.0.100", metadataRuntime: "11.0.0");
        Append(ModuleFile, "dotnet.source_sdk(name=\"dotnet_linux_arm64\",version=\"11.0.101\")\n");
        Contains(Fails("query", "@dotnet//:all", "--lockfile_mode=off"), "Duplicate SDK/runtime repository name: dotnet_linux_arm64");
        CheckCase("version=\"10.0.400\"");
        CheckCase(contents: """
            {"$schema":"https://example.test/global.json", /* block */
            "sdk":{"version":"10.0.400", "rollForward":"disable", "allowPrerelease":false}} // tail
            """);
        CheckCase();
        CheckCase("version=\"10.0.400\",global_json=\"//:global.json\"", error: "Specify exactly one");
        CheckCase(contents: """{"sdk":{}}""", error: "requires sdk.version");
        CheckCase(contents: """{"sdk":{"version":"10.0.400","rollForward":"latestMajor"}}""",
            error: "rollForward must be disable, patch, latestPatch or latestFeature");
        CheckCase(contents: """{"sdk":{"version":"10.0.399","rollForward":"latestPatch"}}""",
            error: "no SDK satisfying global.json");
        CheckCase(contents: """{"sdk":{"version":"10.0.400","rollForward":"latestPatch"}}""");
        CheckCase(contents: """{"sdk":{"version":"10.0.100","rollForward":"latestFeature"}}""");
        CheckCase(contents: """{"sdk":{"version":"10.0.100","rollForward":"LATESTFEATURE"}}""");
        CheckCase(options: ["--repo_env=RULES_MSBUILD_SDK_UPDATE=missing:request"], error: "root module: missing");
        CheckCase("version=\"10.0.400\"", options: ["--repo_env=RULES_MSBUILD_SDK_UPDATE=dotnet:request"],
            error: "edit the exact version pin");
        CheckCase(contents: """{"sdk":{"version":"10.0.400","rollForward":"disable"}}""",
            options: ["--repo_env=RULES_MSBUILD_SDK_UPDATE=dotnet:request"], error: "roll-forward is disabled");
        CheckCase(contents: """{"sdk":{"version":"10.0.400-preview.1","rollForward":"latestPatch","allowPrerelease":false}}""",
            metadataVersion: "10.0.400-preview.2");
        CheckCase(contents: """{"sdk":{"version":"10.0.400","paths":[".dotnet"]}}""",
            error: "Unsupported global.json sdk field: paths");
        CheckCase(contents: """{"sdk":{"version":"10.0.400"},"test":{"runner":"Microsoft.Testing.Platform"}}""",
            error: "Unsupported global.json field: test");
        CheckCase(contents: """{"sdk":{"version":"10.0.400"},"msbuild-sdks":{"Example.Sdk":"1.0.0"}}""");
        CheckCase(contents: """{"sdk":{"version":"10.0.400"},"msbuild-sdks":{"Example.Sdk":42}}""", error: "msbuild-sdks");
        CheckCase("version=\"99.0.100\"", error: "Release metadata must identify exactly one SDK");
    }

    private void RuntimeRepositoryTests()
    {
        NativeArchiveTests();
        Write(BuildFile, "");
        var step = 0;

        void QueryCase(string declaration, string? error = null, string? digest = null, string version = "42.0.7")
        {
            step++;
            var archivePath = Path.GetFullPath($"runtime-{step}.tar.gz");
            using (var fileStream = File.Create(archivePath))
            using (var gzip = new GZipStream(fileStream, CompressionMode.Compress))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
            {
                var dotnetBytes = Encoding.UTF8.GetBytes("#!/bin/sh\nexit 0\n");
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "dotnet")
                {
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
                    DataStream = new MemoryStream(dotnetBytes),
                });
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"shared/Microsoft.NETCore.App/{version}/marker")
                {
                    DataStream = new MemoryStream([]),
                });
            }
            var hash = digest ?? Convert.ToHexStringLower(SHA512.HashData(File.ReadAllBytes(archivePath)));
            var metadataPath = $"releases-{step}.json";
            Save(metadataPath, new JsonObject
            {
                ["releases"] = new JsonArray(new JsonObject
                {
                    ["runtime"] = new JsonObject
                    {
                        ["version"] = "42.0.7",
                        ["files"] = new JsonArray(new JsonObject
                        {
                            ["rid"] = "linux-arm64",
                            ["name"] = "dotnet-runtime-linux-arm64.tar.gz",
                            ["url"] = SdkUri(archivePath),
                            ["hash"] = hash,
                        }),
                    },
                }),
            });
            var body = declaration.Replace("METADATA", JsonSerializer.Serialize(SdkUri(metadataPath)));
            Write(ModuleFile, SdkExtension + body + "\nuse_repo(dotnet,\"runtime\")\n");
            string[] args = ["query", "deps(@runtime//:runtime)", "--lockfile_mode=off",
                "--repository_cache=" + Path.Combine(Scratch, $"repo-cache-{step}")];
            if (error != null) Contains(Fails(args), error);
            else Bazel(args);
        }

        const string core = "dotnet.runtime(name=\"runtime\",version=\"42.0.7\",platforms=[\"linux-arm64\"],metadata_urls=[METADATA])";
        QueryCase(core);
        QueryCase(core + "\n" + core.Replace("name=\"runtime\"", "name=\"runtime_linux_arm64\""),
            error: "Duplicate runtime repository name: runtime_linux_arm64");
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

    private void NativeArchiveTests()
    {
        void Archive(string name, string member, string? error = null, bool badHash = false)
        {
            var path = name + ".tar.gz";
            using (var gzip = new GZipStream(File.Create(path), CompressionMode.Compress))
            using (var tar = new TarWriter(gzip))
            {
                foreach (var entry in new[] { "usr/bin/tool", member })
                {
                    if (entry.EndsWith('/'))
                    {
                        tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, entry));
                        continue;
                    }
                    using var payload = new MemoryStream("tool"u8.ToArray());
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entry) { DataStream = payload });
                }
            }
            var digest = badHash ? new string('0', 64) : Hash(path);
            Write(ModuleFile, SdkExtension + $$"""
                archive = use_repo_rule("@rules_msbuild//msbuild:native_tools.bzl", "native_toolchain_archive")
                archive(name="sysroot", urls=[{{JsonSerializer.Serialize(SdkUri(path))}}], sha256="{{digest}}")
                """);
            Write(BuildFile, """
                load("@rules_msbuild//msbuild:defs.bzl", "msbuild_native_toolchain")
                msbuild_native_toolchain(name="native", root="@sysroot//:files")
                """);
            string[] args = ["build", "//:native", "--lockfile_mode=off"];
            if (error != null) Contains(Fails(args), error);
            else
            {
                Bazel(args);
                Contains(Bazel("query", "deps(@sysroot//:files)", "--lockfile_mode=off"), "root/usr/bin/tool");
            }
        }
        Archive("good", "etc/config");
        Archive("mismatch", "etc/config", "Checksum", badHash: true);
        Archive("missing", "missing/config", "must contain usr and etc");
        Archive("empty", "etc/", "must declare files in usr and etc");
        Archive("nested", "etc/BUILD.bazel", "nested Bazel packages");
    }

    private void WindowsArchivesTests()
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
            return new JsonObject
            {
                ["rid"] = "win-x64",
                ["name"] = name,
                ["url"] = SdkUri(path),
                ["hash"] = Convert.ToHexStringLower(SHA512.HashData(File.ReadAllBytes(path))),
            };
        }

        void WriteModule(string declaration)
        {
            Delete(ModuleLock);
            Write(ModuleFile, "bazel_dep(name=\"platforms\",version=\"1.1.0\")\n" + SdkExtension + declaration + "\nuse_repo(dotnet,\"downloaded\")\n");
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
            Save(metadataPath, new JsonObject
            {
                ["releases"] = new JsonArray(new JsonObject
                {
                    ["sdk"] = new JsonObject
                    {
                        ["version"] = "11.0.100",
                        ["runtime-version"] = "11.0.0",
                        ["files"] = new JsonArray(installer, archive),
                    },
                }),
            });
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
        var buildOut = Bazel("build", "//:inspect", "@downloaded//:dotnet", "--platforms=//:windows", "--lockfile_mode=update");
        Contains(buildOut, "Build completed successfully");
        var info = Json("bazel-bin/inspect.json");
        Check((string?)info["entry_point"] == "dotnet.exe", "Expected dotnet.exe entry point");
        Check((string?)info["rid"] == "win-x64", "Expected win-x64 RID");
        var execRoot = BazelStdout("info", "execution_root").Trim();
        var tree = Path.Combine(execRoot, info["tree"]!.GetValue<string>());
        foreach (var (name, data) in sdkFiles)
            Check(File.ReadAllBytes(Path.Combine(tree, name)).SequenceEqual(data), $"Mismatched payload for {name}");
        var lockText = Read(ModuleLock);
        Contains(lockText, "sdk-v1");
        Contains(lockText, "win-x64");
        Check(!lockText.Contains("linux-arm64", StringComparison.Ordinal), "Unexpected linux-arm64 in win-x64 lockfile");

        // The SDK runner executes dotnet, while both runtime projections only stage target files.
        var projections = Bazel("query",
            """kind("sdk_runner rule|sdk_runtime rule", siblings(kind("sdk_runtime rule", deps(@downloaded//:runtime, 2))))""",
            "--output=build", "--lockfile_mode=update");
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
            Save(metadataPath, new JsonObject
            {
                ["releases"] = new JsonArray(new JsonObject
                {
                    [component] = new JsonObject
                    {
                        ["version"] = "11.0.0",
                        ["files"] = new JsonArray(distracting, archive),
                    },
                }),
            });
            WriteModule($"dotnet.runtime(name=\"downloaded\",version=\"11.0.0\",kind={JsonSerializer.Serialize(kind)},platforms=[\"win-x64\"],metadata_urls=[{JsonSerializer.Serialize(SdkUri(metadataPath))}])");
            var queryOut = Bazel("query", "kind(\"msbuild_runtime\", deps(@downloaded//:runtime))",
                "--output=build", "--lockfile_mode=update");
            Contains(queryOut, "entry_point = \"dotnet.exe\"");
            Contains(queryOut, "runtime_identifier = \"win-x64\"");
        }
    }
}
