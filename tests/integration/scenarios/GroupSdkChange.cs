internal sealed partial class Scenario
{
    private void GroupSdkChange()
    {
        // SDK 11 acquires the .NET Standard 2.1 targeting pack through NuGet.
        Append(ModuleFile, """

            http_file = use_repo_rule("@bazel_tools//tools/build_defs/repo:http.bzl", "http_file")
            http_file(
                name = "netstandard_ref",
                urls = ["https://pkgs.dev.azure.com/dnceng/9ee6d478-d288-47f7-aacc-f6e6d082ae6d/_packaging/45bacae2-5efb-47c8-91e5-8ec20c22b4f8/nuget/v3/flat2/netstandard.library.ref/2.1.0/netstandard.library.ref.2.1.0.nupkg"],
                sha256 = "46ea2fcbd10a817685b85af7ce0c397d12944bdc81209e272de1e05efd33c78a",
                downloaded_file_path = "netstandard.library.ref.2.1.0.nupkg",
            )
            """);
        Write("SdkProbe/SdkProbe.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <ProduceReferenceAssembly>true</ProduceReferenceAssembly>
              </PropertyGroup>
            </Project>
            """);
        Write("SdkProbe/Code.cs", "public sealed class SdkProbe {}");
        Write("SdkProbe/packages.lock.json", """{"version":1,"dependencies":{".NETStandard,Version=v2.1":{}}}""");
        Write("mappings.json", """{"projectDefaults":{"preparedRestore":false}}""");
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_layout", "msbuild_group_contract", "msbuild_project_group")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_nuget_package", "msbuild_package_lock")
            load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
            exports_files(["global.json"])
            msbuild_nuget_package(name = "netstandard_pack", package_id = "NETStandard.Library.Ref", version = "2.1.0",
                archive = "@netstandard_ref//file",
                archive_sha256 = "46ea2fcbd10a817685b85af7ce0c397d12944bdc81209e272de1e05efd33c78a",
                content_hash = "Jr0OqnqkaJJGEVq3w9oNQrIEteD/4QBNg3YOh1cvRjydzwop07+5aWjO/SfEYu6CwBn+dSBKXj8niEvTNy2brA==")
            msbuild_package_lock(name = "lock", packages = [":netstandard_pack"])
            SOURCES = ["global.json"] + glob(["SdkProbe/*"])
            msbuild_project_group(name = "probe_group", projects = ["SdkProbe/SdkProbe.csproj"], framework = "netstandard2.1",
                srcs = glob(["SdkProbe/*"]), shared_srcs = ["global.json"])
            msbuild_sync(name = "probe_sync", group = ":probe_group", contract_only = True, package_lock = ":lock",
                mappings = "mappings.json", resolve_references = False)
            msbuild_group_contract(name = "probe_contract", sync = ":probe_sync", group = ":probe_group")
            msbuild_graph(name = "probe_build", contract = ":probe_contract", split_outputs = True, linux_stable_paths = False)
            msbuild_sync(name = "whole_contract", projects = ["SdkProbe/SdkProbe.csproj"], srcs = SOURCES,
                contract_only = True, package_lock = ":lock", mappings = "mappings.json", resolve_references = False)
            msbuild_graph(name = "whole", contract = ":whole_contract", srcs = SOURCES, package_lock = ":lock", linux_stable_paths = False,
                profile_build = True, project_outputs = {"SdkProbe/SdkProbe.csproj|netstandard2.1": ["SdkProbe/bin/Release/netstandard2.1", "SdkProbe.dll", "Library"]})
            msbuild_graph_layout(name = "control", graph = ":whole", project = "SdkProbe/SdkProbe.csproj")
            msbuild_graph_layout(name = "delivery", graph = ":probe_build", project = "SdkProbe/SdkProbe.csproj")
            """);
        void Build(string version)
        {
            string trace = Path.Combine(Temp, "sdk-" + version + ".execution.json");
            Bazel("build", "//:delivery", "//:control", "--jobs=1", "--execution_log_json_file=" + trace);
            GroupCompilers("SDK " + version, trace, ["probe_build"]);
            Check((string?)Json(GroupContract("probe_sync", "probe_group"))["SdkVersion"] == version,
                "Group contract selected the wrong SDK");
            VerifyWholeCompile("SDK " + version, trace, 1);
            VerifyGroupLayout("SDK " + version, "delivery", "control");
        }
        Build("11.0.100");
        // Keep the target framework and all project sources fixed across the SDK edit.
        Write("global.json", """{"sdk":{"version":"10.0.302","rollForward":"disable"}}""");
        const string global = """global_json = "//:global.json",""";
        Replace(ModuleFile, global, global + $" metadata_urls = [{JsonSerializer.Serialize(SdkUri(Env("GROUP_SDK_METADATA")))}],");
        Build("10.0.302");
    }
}
