internal sealed partial class Scenario
{
    public void SourceSdk()
    {
        const string arm = "linux-arm64", sdk = "11.0.101", runtime = "11.0.1";
        const string duplicate = "Duplicate SDK/runtime repository name", runtimeDuplicate = "Duplicate runtime repository name";
        const string standalone = $"dotnet.sdk for source builds supports only version {sdk}";
        const string web = ", kind = \"aspnetcore-standalone\"", core = ", kind = \"coreclr\"";
        const string stages = "labels(stages, @dotnet//:product)";
        const string all = "@dotnet//:all";
        var original = Read(ModuleFile);
        var prefix = original[..original.IndexOf("dotnet.sdk(", StringComparison.Ordinal)];
        void Declare(string kind, string attrs, string? extra = null)
        {
            var register = kind == "runtime" ? "" : "register_toolchains(\"@dotnet//:all\")\n";
            Write(ModuleFile, $"{prefix}dotnet.{kind}(name = \"dotnet\", {attrs})\n{extra}\nuse_repo(dotnet, \"dotnet\")\n{register}");
        }
        void Source(string kind, string version, string options = "", string? conflict = null) =>
            Declare(kind, $"source = True, version = \"{version}\", platforms = [\"{arm}\"]{options}",
                conflict == null ? null : $"dotnet.sdk(source = True, name = \"{conflict}\", version = \"{sdk}\")");
        void Reject(string message) => Contains(Fails("query", all), message);
        void Targets(params string[] targets)
        {
            var output = BazelStdout("query", all);
            foreach (string target in targets) Contains(output, "//:" + target);
        }
        void Inventory(string version, string options, string package)
        {
            Source("runtime", version, options: options);
            Append(ModuleFile, "use_repo(dotnet, \"dotnet_packages\")\n");
            Contains(BazelStdout("query", "@dotnet_packages//:all"), "//:" + package);
        }

        Source("sdk", sdk);
        // Exercise load visibility in a real source package inside the rules repository.
        const string probe = "msbuild/source_sdk/visibility_probe";
        var build = Path.Combine(Rules, probe, "BUILD.bazel");
        var query = $"@rules_msbuild//{probe}:all";
        Write(build, """
            load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS")
            filegroup(name = "platforms", tags = SDK_PLATFORMS.keys())
            """);
        Contains(Fails("query", query), "sdk_repositories.bzl is not visible for loading");
        Replace(build, "//msbuild/private:sdk_repositories.bzl", "@rules_msbuild//msbuild:extension_api.bzl");
        Contains(BazelStdout("query", query), ":platforms");

        Targets("doctor", "prepare", "product", "layout", "archive", "distribution", "compiler_test", "sdk_registered", "sdk_native_runtime_registered");
        Contains(BazelStdout("query", "kind(source_controller, labels(controller, @dotnet//:prepare))"), "//:controller");
        Contains(BazelStdout("query", "labels(product, @dotnet//:layout)"), "//:product");
        Contains(BazelStdout("query", "labels(layout, @dotnet//:archive)"), "//:layout");
        Check(BazelStdout("query", stages) == "", "Unexpected component stages");
        Source("sdk", sdk, options: ", components = True, split_fsharp = True");
        Targets("component_runtime", "component_compiler", "component_aspnetcore", "component_fsharp");
        Contains(BazelStdout("query", "attr(split_fsharp, 1, @dotnet//:product)"), "//:product");
        Source("sdk", sdk, options: ", components = True");
        Targets("component_runtime", "component_compiler", "component_aspnetcore");
        var components = BazelStdout("query", stages);
        foreach (var stage in new[] { "runtime", "compiler" }) Contains(components, "//msbuild/source_sdk:" + stage + ".sh");

        Declare("sdk", $"version = \"{sdk}\", platforms = [\"{Rid}\"]");
        // Downloaded SDKs must work without source-worker prerequisites in the rules archive.
        var preflight = Path.Combine(Rules, "msbuild/source_sdk/preflight.sh");
        var pin = Path.Combine(Rules, "msbuild/source_native/debian-trixie.sha256");
        File.Move(preflight, preflight + ".unused");
        File.Move(pin, pin + ".unused");
        var old = Environment.GetEnvironmentVariable("RULES_MSBUILD_BAZEL");
        try
        {
            Environment.SetEnvironmentVariable("RULES_MSBUILD_BAZEL", IntegrationDir + "/sdk_doctor_fixture.sh");
            var doctor = BazelStdout("run", "@dotnet//:doctor");
            Contains(doctor, $"SDK {sdk} (downloaded)");
            Contains(doctor, "remote_cache option found");
            Directory.CreateDirectory(Temp + "/execroot");
            var storage = BazelStdout("run", "@dotnet//:doctor", "--", "--storage");
            Contains(storage, Temp + "/execroot");
            Check(!Regex.IsMatch(doctor + storage, "secret.invalid|private/path"), "Doctor leaked private settings");
        }
        finally
        {
            Environment.SetEnvironmentVariable("RULES_MSBUILD_BAZEL", old);
            File.Move(pin + ".unused", pin);
            File.Move(preflight + ".unused", preflight);
        }

        Write("global.json", JsonSerializer.Serialize(new { sdk = new { version = sdk, rollForward = "disable" } }));
        Declare("sdk", "source = True, components = True, global_json = \"//:global.json\"");
        Contains(BazelStdout("query", stages), "//msbuild/source_sdk:compiler.sh");
        Declare("sdk", "source = True, global_json = \"//:global.json\"");
        Check(BazelStdout("query", stages) == "", "Source SDK must default to the full VMR");
        foreach (var source in new[] { "True", "False" })
        {
            Declare("sdk", $"source = {source}, version = \"{sdk}\", runtime = \"standalone\"");
            Targets("doctor", "runtime", "sdk_registered", "sdk_runtime_registered", "sdk_layout");
        }
        Declare("sdk", "source = True, version = \"10.0.100\"");
        Reject(standalone);
        Declare("sdk", $"version = \"{sdk}\", runtime = \"standalone\", platforms = [\"linux-x64\"]");
        Targets("sdk_registered", "sdk_runtime_registered", "sdk_layout");
        Declare("sdk", $"source = True, version = \"{sdk}\", platforms = [\"linux-x64\"]");
        Targets("product", "archive", "sdk_registered");
        Append(ModuleFile, "use_repo(dotnet, \"dotnet_toolchains\")\n");
        var hub = BazelStdout("query", "@dotnet_toolchains//:all", "--output=build");
        Contains(hub, "x86_64");
        Check(!hub.Contains("aarch64"), "Unexpected ARM64 registration for an x64 SDK");
        Contains(BazelStdout("query", "attr(exec_compatible_with, x86_64, @dotnet//:product)"), "//:product");
        Contains(BazelStdout("query", "attr(exec_compatible_with, x86_64, @dotnet//:controller)"), "//:controller");
        Declare("runtime", $"source = True, version = \"{runtime}\", platforms = [\"linux-x64\"]{core}");
        Targets("runtime", "runtime_packs");
        foreach (var option in new[] { "components", "split_fsharp" })
        {
            Declare("sdk", $"version = \"{sdk}\", {option} = True");
            Reject("require source = True");
        }
        Source("sdk", sdk, ", split_fsharp = True");
        Reject("split_fsharp requires components = True");
        Declare("runtime", $"version = \"{runtime}\"{web}");
        Reject("aspnetcore-standalone requires source = True");
        foreach (var kind in new[] { "sdk", "runtime" })
        {
            Source(kind, kind == "sdk" ? sdk : runtime, ", metadata_urls = [\"https://example.invalid/releases.json\"]");
            Reject("Remove metadata_urls");
        }
        foreach (var conflict in new[] { "dotnet", "dotnet_controller", "dotnet_inputs" })
        {
            Source("sdk", sdk, conflict: conflict);
            Reject(duplicate + ": " + conflict);
        }
        Source("sdk", sdk, conflict: "dotnet_native");
        Targets("product");
        Declare("runtime", $"source = True, version = \"{runtime}\"");
        var products = BazelStdout("query", all);
        Contains(products, "//:runtime");
        Contains(products, "//:runtime_package");
        Check(!Regex.IsMatch(products, "(?m)//:archive$|sdk_registered"), "Runtime exposed SDK products");
        Contains(BazelStdout("query", "labels(sdk, @dotnet//:layout)"), "//:sdk_layout");
        Source("runtime", runtime, conflict: "dotnet");
        Reject(duplicate);
        Inventory("10.0.16", "", "microsoft.netcore.app.ref__10.0.16");
        foreach (var repo in new[] { "dotnet_native", "dotnet_bootstrap" })
        {
            Source("runtime", "10.0.16", conflict: repo);
            Reject(runtimeDuplicate);
        }
        Source("runtime", "10.0.16", conflict: "dotnet_native_tools");
        Append(ModuleFile, "use_repo(dotnet, \"dotnet_native_tools\")\n");
        Contains(BazelStdout("query", "@dotnet_native_tools//:all"), "//:product");
        Inventory(runtime, core, "microsoft.dotnet.xlifftasks__11.0.0-beta.26565.102");
        Inventory(runtime, web, "microsoft.dotnet.arcade.sdk__11.0.0-beta.26565.102");
        Source("runtime", runtime, options: web, conflict: "dotnet_web");
        Reject(runtimeDuplicate);

        var distribution = Rules + "/msbuild/source_sdk/distribution.sh";
        var output = Scratch + "/distribution";
        var input = Scratch + "/sdk.tar.gz";
        Write(input, "archive contents");
        const string url = "https://packages.example/immutable-build";
        Contains(RunFails("bash", distribution, input, arm, sdk, runtime, url + "?token=value", output), "without credentials");
        Run("bash", distribution, input, arm, sdk, runtime, url, output);
        RunFails("bash", distribution, input, arm, sdk, runtime, url, output);
        var file = JsonNode.Parse(Read(output + "/releases.json"))!["releases"]![0]!["sdk"]!["files"]![0]!;
        var archive = $"dotnet-sdk-{sdk}-{arm}.tar.gz";
        Check((string?)file["url"] == url + "/" + archive && Hash(output + "/" + archive) == Hash(input), "Wrong staged archive");
        Check((string?)file["hash"] == Convert.ToHexStringLower(SHA512.HashData(File.ReadAllBytes(input))), "Wrong archive digest");
        Run("bash", IntegrationDir + "/source_sdk_progress.sh", Scratch);
    }
}
