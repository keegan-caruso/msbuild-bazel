internal sealed partial class Scenario
{
    private JsonObject SdkFacts(string key, string path = ModuleLock) => Json(path)["facts"]!.AsObject()
        .Select(v => v.Value!.AsObject()).First(v => v.ContainsKey(key));

    // An archive with just the layout entries consumed by the repository rules.
    private JsonObject SdkRelease(string kind, string version, string archive, string? runtime, bool core = true)
    {
        var dir = Scratch + "/layout-" + archive;
        Directory.CreateDirectory(dir);
        if (runtime != null) Directory.CreateDirectory($"{dir}/sdk/{version}");
        if (core) Directory.CreateDirectory($"{dir}/shared/Microsoft.NETCore.App/{runtime ?? version}");
        File.Copy("/bin/true", dir + "/dotnet");
        Run("tar", "-czf", archive, "-C", dir, ".");
        var sha = Convert.ToHexStringLower(SHA512.HashData(File.ReadAllBytes(archive)));
        var files = new JsonArray();
        foreach (var rid in new[] { "linux-arm64", "linux-x64" })
        {
            if (kind == "runtime")
                files.Add(new JsonObject { ["rid"] = rid, ["name"] = $"dotnet-apphost-pack-{rid}.tar.gz", ["url"] = "file:///missing-apphost", ["hash"] = "bad" });
            var prefix = kind == "aspnetcore-runtime" ? kind : "dotnet-" + kind;
            files.Add(new JsonObject { ["rid"] = rid, ["name"] = $"{prefix}-{rid}.tar.gz", ["url"] = SdkUri(archive), ["hash"] = sha });
            if (kind == "aspnetcore-runtime") break;
        }
        var product = new JsonObject { ["version"] = version, ["files"] = files };
        if (runtime != null) product["runtime-version"] = runtime;
        return new JsonObject { [kind] = product };
    }

    private void ExpandSdkPlatforms() => Replace(ModuleFile, $"platforms=[\"{Rid}\"]", "platforms=[\"linux-arm64\",\"linux-x64\"]");
    private void RefreshSdkExtension() => Append(Rules + "/msbuild/private/sdk_metadata.bzl", "\n# Force extension reevaluation.\n");

    private void SyntheticLock(bool sdk)
    {
        string kind = sdk ? "sdk" : "runtime", version = sdk ? "42.0.123" : "42.0.7";
        string archive = kind + ".tar.gz", key = kind + "-v1";
        var files = new[] { ModuleFile, BuildFile, "global.json" }.ToDictionary(p => p, p => Read(p));
        var metadata = new JsonObject { ["releases"] = new JsonArray(SdkRelease(kind, version, archive, sdk ? "42.0.7" : null)) };
        Save("releases.json", metadata);
        Write("global.json", """{"sdk":{"version":"42.0.123","rollForward":"disable"}}""");
        Write(BuildFile, sdk ? "exports_files([\"global.json\"])\n" : "\n");
        string pin = sdk ? "global_json=\"//:global.json\"" : "version=\"42.0.7\"";
        string Declaration(string name) => $"dotnet.{kind}(name=\"{name}\",{pin},platforms=[\"{Rid}\"],metadata_urls=[\"{SdkUri("releases.json")}\"])\nuse_repo(dotnet,\"{name}\")\n";
        Write(ModuleFile, $"module(name=\"{kind}_lock_fixture\")\n" + SdkExtension + Declaration("supplied"));
        string[] request = sdk ? ["build", "@supplied//:files"] : ["query", "deps(@supplied//:runtime)"];
        Bazel(request);
        JsonNode Selection() => SdkFacts(key)[key]!.AsObject().First().Value!;
        var good = File.ReadAllBytes(archive);
        if (sdk) Check((string?)Selection()["runtime"] == "42.0.7", "SDK runtime");
        Check((string?)Selection()["platforms"]![Rid]!["integrity"] == "sha512-" + Convert.ToBase64String(SHA512.HashData(good)), "Archive integrity");
        ExpandSdkPlatforms();
        Bazel(request);
        Check(Selection()["platforms"]!.AsObject().Select(p => p.Key).Order().SequenceEqual(["linux-arm64", "linux-x64"]), "Platform expansion");
        File.Move("releases.json", "unavailable.json");
        if (sdk)
        {
            SdkClone("clone", () =>
            {
                SdkBatch("clone-base", [..request, StrictLock]);
                var binary = Env("BAZEL_9").Split(' ').Single(p => p.EndsWith("/bazel_binary"));
                SdkBatch("cross-update", request, binary: binary);
                SdkBatch("cross-strict", [..request, StrictLock], binary: binary);
            });
        }
        else SdkBatch("locked", [..request, StrictLock, ..SdkCache()]);
        Append(ModuleFile, Declaration("second").Replace($"platforms=[\"{Rid}\"]", "platforms=[\"linux-arm64\",\"linux-x64\"]"));
        Bazel(request[0], request[1].Replace("supplied", "second"));
        RefreshSdkExtension();
        Bazel(request);
        var wrong = sdk ? "42.0.124" : "42.0.8";
        var pinFile = sdk ? "global.json" : ModuleFile;
        Replace(pinFile, version, wrong);
        // A reproducible extension can resolve new metadata, but strict mode must reject new facts.
        Write("releases.json", Read("unavailable.json").Replace(version, wrong));
        Contains(Fails([..request, StrictLock]), "changed its facts");
        Delete("releases.json");
        File.Move("unavailable.json", "releases.json");
        Contains(Fails(request), $"Release metadata must identify exactly one {(sdk ? "SDK" : "runtime")}");
        var product = metadata["releases"]![0]![kind]!;
        if (sdk) product["version"] = wrong;
        else Replace(pinFile, wrong, version);
        product["files"]![sdk ? 0 : 1]!["hash"] = "bad";
        Save("bad-releases.json", metadata);
        Replace(ModuleFile, "/releases.json", "/bad-releases.json");
        Contains(Fails(request), $"Release metadata {(sdk ? "SDK" : "runtime")} hash must be SHA-512 hex");
        if (sdk) Replace(pinFile, wrong, version);
        Replace(ModuleFile, "/bad-releases.json", "/releases.json");
        Bazel(request);
        Write(archive, "corrupt");
        void Corrupt() => Contains(SdkBatch("corrupt", [..request, StrictLock, "--repository_cache=" + Scratch + "/empty-cache"], fail: true), "Checksum");
        if (sdk) SdkClone("clone", Corrupt);
        else Corrupt();
        File.WriteAllBytes(archive, good);
        if (sdk)
        {
            Write("wrong-runtime.json", Read("releases.json").Replace("42.0.7", "42.0.8"));
            Replace(ModuleFile, "/releases.json", "/wrong-runtime.json");
            Contains(Fails(request), "SDK archive is missing declared layout component");
        }
        foreach (var (path, value) in files) Write(path, value);
    }

    private void SdkLock()
    {
        SyntheticLock(true);
        Copy(Env("SDK_QUALIFICATION_METADATA"), "sdk-metadata.json");
        SelectSdk(metadata: "sdk-metadata.json");
        QuickstartSync();
        Bazel("run", "//:sync");
        QuickstartTargets();
        Contains(Bazel("run", "//:app"), Greeting);
        Bazel("test", "//:tests", "--test_output=errors");
        Bazel("run", "//:sync", "--", "--check");
        Check((string?)Json("graph.generated.json")["SdkVersion"] == "10.0.302", "SDK version");
        Delete("sdk-metadata.json");
        SdkClone("real-clone", () =>
        {
            SdkBatch("real-base", ["test", "//:tests", StrictLock, "--test_output=errors"]);
            SdkOffline("build", "@dotnet//:files");
        }, "App", "Library", "Tests", "graph.generated.json", "graph.generated.bzl");
    }
}
