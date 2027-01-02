internal sealed partial class Qualification
{
    private static string Release11 => Combine(Rules, "msbuild/source_sdk/pin-linux-11.json");

    private static string Runtime(string sdk)
    {
        var release = Read(Release11)["releaseManifest"]!;
        return sdk == (string?)release["sdkVersion"]
            ? release["runtimeVersion"]!.ToString()
            : sdk[..sdk.LastIndexOf('.')] + ".0";
    }

    private static void Prepare(Options options)
    {
        bool managed = options.Flag("managed-only"), zstd = options.Flag("sdk-zstd");
        var arch = options.Value("architecture") ?? "arm64";
        Require(arch is "arm64" or "x64", "Unsupported architecture");
        string workspace = options.Paths(1).Single();
        Fresh(workspace);
        var pin = Read(Release11);
        var release = pin["releaseManifest"]!;
        Declarations(workspace, Rules, release, managed, zstd, arch);
        SmokeProject(workspace, release);
        Write(Combine(workspace, "acquisition.json"), new
        {
            platform = "linux-" + arch, sourceRevision = pin["sourceRevision"], sourceArchiveSha256 = pin["sourceArchive"]!["sha256"],
            bootstrapSdkVersion = pin["bootstrapSdkVersion"], sdkZstd = zstd, managedOnly = managed
        });
    }

    private static void Declarations(string workspace, string rules, JsonNode release, bool managed, bool zstd, string arch)
    {
        var sdk = release["sdkVersion"]!.ToString();
        var runtime = release["runtimeVersion"]!.ToString();
        List<string> module = [
            "module(name=\"source_sdk_action\")",
            "bazel_dep(name=\"platforms\",version=\"1.1.0\")",
            "bazel_dep(name=\"rules_msbuild\",version=\"0.0.0\")"
        ];
        if (zstd)
        {
            module.Add("""bazel_dep(name="zstd",version="1.5.7.bcr.3")""");
        }
        module.Add("bazel_dep(name=\"rules_cc\",version=\"0.2.31\")");
        module.Add($"local_path_override(module_name=\"rules_msbuild\",path={Literal(rules)})");
        module.Add("dotnet_source=use_extension(\"@rules_msbuild//msbuild/source_sdk:extensions.bzl\",\"dotnet_source\")");
        var rid = "linux-" + arch;
        var worker = arch == "x64" ? "source_build_x64_platform" : "source_build_platform";
        module.Add($"dotnet_source.sdk(name=\"producer\",version={Literal(sdk)},platforms=[{Literal(rid)}])");
        module.Add($"register_execution_platforms(\"@rules_msbuild//msbuild/source_native:{worker}\")");
        module.Add("use_repo(dotnet_source,\"producer\")");
        module.Add("register_toolchains(\"//:produced_managed_registered\",\"//:produced_managed_native_runtime_registered\",\"//:produced_runtime_registered\")");
        File.WriteAllLines(Combine(workspace, "MODULE.bazel"), module);

        void Stage(string name) => File.Copy(Combine(Here, name), Combine(workspace, name));
        Stage("sdk_declarations.bzl");
        List<string> build = ["load(\":sdk_declarations.bzl\", \"sdk_targets\")"];
        Stage("runtime_strip.bzl");
        var inventory = Read(Combine(Here, "sdk-layout-linux-arm64-11.json"));
        Require((string?)inventory["sdkVersion"] == sdk, "Pinned SDK layout version mismatch");
        // Require the same SDK inventory on both workers, with RID-specific pack names.
        var packs = inventory["packNames"]!.Deserialize<string[]>()!
            .Select(name => name.Replace("debian.13-arm64", "debian.13-" + arch)).ToArray();
        var aot = packs.Where(name => name.Contains(".NativeAOT.") || name.EndsWith(".ILCompiler", StringComparison.Ordinal));
        var layout = $"dict(split_frameworks=True,sdk_version={Literal(sdk)},sdk_files={Literal(inventory["files"]!)},"
            + $"sdk_directories={Literal(inventory["directories"]!)},pack_names={Literal(packs)},native_aot_packs={Literal(aot)})";
        build.Add($"sdk_targets(sdk_version={Literal(sdk)},runtime_version={Literal(runtime)},"
            + $"rid={Literal(rid)},layout={layout},managed_only={managed},zstd={zstd})");
        File.WriteAllLines(Combine(workspace, "BUILD.bazel"), build);
    }

    private static void SmokeProject(string root, JsonNode release)
    {
        var sdk = release["sdkVersion"]!.ToString();
        var framework = "net" + sdk.Split('.')[0] + ".0";
        File.WriteAllText(Combine(root, "App.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>{framework}</TargetFramework><OutputType>Exe</OutputType><UseAppHost>false</UseAppHost><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include="App.cs" /></ItemGroup></Project>
            """);
        File.WriteAllText(Combine(root, "App.cs"), $"""
            System.Console.WriteLine("SDK_FROM_SOURCE="+System.Environment.Version); return System.Environment.Version.ToString()=="{release["runtimeVersion"]}" ? 0 : 1;
            """);
        Write(Combine(root, "app-contract.json"), new
        {
            Version = 1, Entry = "App.csproj", SdkVersion = sdk, Properties = new { Configuration = "Release" },
            RestorePlan = "ProjectOnly", RestoreLockedMode = Array.Empty<string>(), ExecutionEngine = "InProcess",
            SharedInputs = Array.Empty<string>(), Projects = new Dictionary<string, object>
            {
                ["App.csproj"] = new { Inputs = new[] { "App.csproj", "App.cs" },
                    OutputDirectories = new[] { "bin/Release/" + framework, "obj/Release/" + framework } }
            }
        });
    }
}
