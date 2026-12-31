internal sealed partial class Scenario
{
    private void Providers()
    {
        WindowsSdk();
        PackNumber();
        Copy(IntegrationDir + "/fixtures/providers/consumer.bzl", "consumer.bzl");
        Write(BuildFile, $$"""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_contract", "msbuild_graph", "msbuild_graph_layout",
                 "msbuild_graph_output", "msbuild_layout", "msbuild_nuget_package", "msbuild_package_lock",
                 "msbuild_project_group", "msbuild_runtime", "msbuild_tool")
            load(":consumer.bzl", "consumer")

            exports_files(["global.json"])
            LIB = "Library/Library.csproj"
            SOURCES = glob(["Library/*.cs", "Library/*.csproj"])
            msbuild_contract(name = "contract", projects = [LIB], srcs = SOURCES)
            msbuild_graph(name = "ordinary", contract = ":contract", retain_intermediates = True)
            msbuild_graph_layout(name = "layout", graph = ":ordinary", project = LIB)
            msbuild_project_group(name = "group", projects = [LIB], framework = "net11.0", srcs = SOURCES)
            msbuild_contract(name = "scoped", group = ":group")
            msbuild_graph(name = "grouped", contract = ":scoped", split_outputs = False)
            msbuild_graph(name = "split", contract = ":scoped", split_outputs = True)
            msbuild_graph(name = "partial", contract = ":scoped", output_layouts = [])
            msbuild_graph_output(name = "assembly", graph = ":partial", project = LIB)

            msbuild_layout(name = "static", paths = {"global.json": "config.json"})
            msbuild_tool(name = "binding", layout = ":static", entry_point = "config.json", property_name = "TaskPath")
            msbuild_runtime(name = "host", layout = ":layout", entry_point = "Library.dll", env = {"MODE": "test"})
            {{NugetArchive("number", "Number", "1.0.0", "Number.1.0.0.nupkg")}}
            msbuild_package_lock(name = "lock", packages = [":number"])
            consumer(name = "outputs", ordinary = ":ordinary", grouped = ":grouped", split = ":split",
                     partial = ":partial", layout = ":layout", static_layout = ":static", binding = ":binding",
                     nuget = ":number", lock = ":lock", host = ":host", sdk_host = "@dotnet//:sdk_host",
                     config = "global.json", archive = "Number.1.0.0.nupkg", assembly = ":assembly")
            """);
        Bazel("build", "//:outputs", "--jobs=2");
        Check(File.Exists("bazel-bin/layout.layout/Library.dll"), "Consumer failed to forward the ordinary runtime tree");
    }
}
