internal sealed partial class Scenario
{
    private void SourceSdk()
    {
        const string arm = "linux-arm64", sdk = "11.0.101", runtime = "11.0.1";
        const string duplicate = "Duplicate SDK/runtime repository name", runtimeDuplicate = "Duplicate runtime repository name";
        const string sdkOnly = "dotnet.source_sdk supports only", runtimeOnly = "dotnet.source_runtime supports only";
        const string standalone = $"requires SDK {sdk} and linux-arm64";
        const string web = ", kind = \"aspnetcore-standalone\"", core = ", kind = \"coreclr\"";
        const string stages = "labels(stages, @dotnet//:product)";
        const string all = "@dotnet//:all";
        var original = Read(ModuleFile);
        var prefix = original[..original.IndexOf("dotnet.sdk(", StringComparison.Ordinal)];
        void Declare(string kind, string attrs, string? extra = null)
        {
            var register = kind == "source_runtime" ? "" : "register_toolchains(\"@dotnet//:all\")\n";
            Write(ModuleFile, $"{prefix}dotnet.{kind}(name = \"dotnet\", {attrs})\n{extra}\nuse_repo(dotnet, \"dotnet\")\n{register}");
        }
        void Source(string kind, string version, string platform = arm, string options = "", string? conflict = null) =>
            Declare("source_" + kind, $"version = \"{version}\", platforms = [\"{platform}\"]{options}",
                conflict == null ? null : $"dotnet.source_sdk(name = \"{conflict}\", version = \"{sdk}\")");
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
        Targets("doctor", "prepare", "product", "layout", "archive", "sdk_registered", "sdk_native_runtime_registered");
        Contains(BazelStdout("query", "labels(product, @dotnet//:layout)"), "//:product");
        Contains(BazelStdout("query", "labels(layout, @dotnet//:archive)"), "//:layout");
        Check(BazelStdout("query", stages) == "", "Unexpected component stages");
        Source("sdk", sdk, options: ", split_fsharp = True");
        Reject("split_fsharp requires components = True");
        Source("sdk", sdk, options: ", components = True, split_fsharp = True");
        Contains(BazelStdout("query", "attr(split_fsharp, 1, @dotnet//:product)"), "//:product");
        Source("sdk", sdk, options: ", components = True");
        var components = BazelStdout("query", stages);
        foreach (var stage in new[] { "runtime", "compiler" }) Contains(components, "//msbuild/source_sdk:" + stage + ".sh");

        Declare("sdk", $"version = \"{sdk}\", platforms = [\"{Rid}\"]");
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
        finally { Environment.SetEnvironmentVariable("RULES_MSBUILD_BAZEL", old); }

        Write("global.json", JsonSerializer.Serialize(new { sdk = new { version = sdk, rollForward = "disable" } }));
        Declare("sdk", "source = True, global_json = \"//:global.json\"");
        Contains(BazelStdout("query", stages), "//msbuild/source_sdk:compiler.sh");
        foreach (var source in new[] { "True", "False" })
        {
            Declare("sdk", $"source = {source}, version = \"{sdk}\", runtime = \"standalone\"");
            Targets("doctor", "runtime", "sdk_registered", "sdk_runtime_registered", "sdk_layout");
        }
        Declare("sdk", "source = True, version = \"10.0.100\"");
        Reject(standalone);
        Declare("sdk", $"version = \"{sdk}\", runtime = \"standalone\", platforms = [\"linux-x64\"]");
        Reject(standalone);
        Source("sdk", "10.0.100");
        Reject(sdkOnly);
        Source("sdk", "11.0.100");
        Reject(sdkOnly);
        Source("sdk", sdk, "linux-x64");
        Reject(sdkOnly);
        foreach (var conflict in new[] { "dotnet", "dotnet_controller", "dotnet_inputs", "dotnet_native" })
        {
            Source("sdk", sdk, conflict: conflict);
            Reject(duplicate + ": " + conflict);
        }
        Source("runtime", runtime);
        var products = BazelStdout("query", all);
        Contains(products, "//:runtime");
        Contains(products, "//:runtime_package");
        Check(!Regex.IsMatch(products, "(?m)//:archive$|sdk_registered"), "Runtime exposed SDK products");
        Contains(BazelStdout("query", "labels(sdk, @dotnet//:layout)"), "//:sdk_layout");
        Source("runtime", "11.0.0");
        Reject(runtimeOnly);
        Source("runtime", sdk);
        Reject(runtimeOnly);
        Source("runtime", runtime, "linux-x64");
        Reject(runtimeOnly);
        Source("runtime", runtime, conflict: "dotnet");
        Reject(duplicate);
        Inventory("10.0.0", "", "microsoft.netcore.app.ref__10.0.15");
        Source("runtime", "10.0.0", "osx-arm64");
        Reject(runtimeOnly);
        foreach (var repo in new[] { "dotnet_native", "dotnet_bootstrap" })
        {
            Source("runtime", "10.0.0", conflict: repo);
            Reject(runtimeDuplicate);
        }
        Inventory(runtime, core, "microsoft.dotnet.xlifftasks__11.0.0-beta.26565.102");
        Source("runtime", runtime, "linux-x64", core);
        Reject(runtimeOnly);
        Source("runtime", runtime, options: ", kind = \"aspnetcore\", system_bwrap = True");
        Reject("system_bwrap applies only to standalone runtimes");
        Inventory(runtime, web, "microsoft.dotnet.arcade.sdk__11.0.0-beta.26565.102");
        Source("runtime", "10.0.0", options: web);
        Reject($"Standalone ASP.NET Core requires {runtime}");
        Source("runtime", runtime, options: web, conflict: "dotnet_web");
        Reject(runtimeDuplicate);

        // These controls override Bash builtins and observe a running shell pipeline.
        Run("bash", IntegrationDir + "/source_sdk_host.sh", Scratch);
    }
}
