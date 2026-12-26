"""Common targets for the full and component source-SDK qualification workspaces."""

load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_runner", "msbuild_graph_test")
load("@rules_msbuild//msbuild:sdk.bzl", "msbuild_sdk")

# Copied into the qualification workspace, matching its existing runtime binding.
# buildifier: disable=bzl-visibility
load("@rules_msbuild//msbuild/private:sdk_bootstrap.bzl", "sdk_runtime")
load(":source_action.bzl", "sdk_layout", "sdk_zstd")

# The qualification and benchmark commands share these fixed target names.
# buildifier: disable=unnamed-macro
def sdk_targets(producer, sdk_version, runtime_version, architecture, layout = {}, components = None, managed_only = False, zstd = False, system_bwrap = False, strip_runtime = None):
    """Declare producer, toolchains, smoke test and optional compressed outputs.

    Args:
        producer: Full source_sdk or component sdk_components macro.
        sdk_version: Produced SDK identity.
        runtime_version: Produced runtime identity.
        architecture: Native Linux arm64 or x64 architecture.
        layout: Qualified split-layout inventory, or empty for legacy layouts.
        components: Evaluated component dependency graph, or None for a full build.
        managed_only: Extract the managed compiler closure and retain a full SDK target.
        zstd: Declare optional lossless recompression and extraction outputs.
        system_bwrap: Use the declared native environment's Bubblewrap.
        strip_runtime: Qualified ARM64 SDK11 runtime derivative, or None.
    """
    rid = "linux-" + architecture
    framework = "net" + sdk_version.split(".")[0] + ".0"
    inputs = dict(driver_sdk = "@controller//:sdk_host", driver_project = "Driver.csproj", driver_source = "Driver.cs", sandbox = "bwrap", native_tools = "native.tar", bootstrap = "bootstrap.tar", exec_compatible_with = ["@platforms//os:linux", "@platforms//cpu:" + ("aarch64" if architecture == "arm64" else "x86_64")])
    if system_bwrap:
        inputs["system_bwrap"] = True
    if components == None:
        inputs["sources"] = "sources.tar"
    else:
        inputs["graph"] = components
    producer(name = "sdk", **inputs)
    for name in ["evidence", "driver"]:
        native.filegroup(name = name, srcs = [":sdk"], output_group = name)
    sdk_layout(name = "layout", archive = ":sdk", **dict(layout, **({"managed_only": True} if managed_only else {})))
    native.filegroup(name = "dotnet", srcs = [":layout"], output_group = "dotnet")
    if managed_only:
        sdk_layout(name = "full_layout", archive = ":sdk", **layout)
        native.filegroup(name = "full_dotnet", srcs = [":full_layout"], output_group = "dotnet")
    identity = dict(sdk_version = sdk_version, runtime_version = runtime_version, runtime_identifier = rid)
    msbuild_sdk(name = "produced", dotnet = ":full_dotnet" if managed_only else ":dotnet", files = [":full_layout" if managed_only else ":layout"], **identity)
    runtime = {}
    if strip_runtime != None:
        native.filegroup(name = "core_files", srcs = [":layout"], output_group = "core_runtime")
        sdk_runtime(name = "console_runtime", dotnet = ":dotnet", files = ":core_files", runtime_only = True, runtime_identifier = rid, version = runtime_version)
        strip_runtime(name = "stripped_console_runtime", runtime = ":console_runtime")
        native.filegroup(name = "managed_layout", srcs = [":layout"], output_group = "managed")
        msbuild_sdk(name = "produced_managed", dotnet = ":dotnet", files = [":managed_layout"], share_native_runtime = True, **identity)
        runtime["runtime_host"] = ":stripped_console_runtime"
    msbuild_graph_runner(name = "runner")
    msbuild_graph(name = "graph", runner = ":runner", contract = "app-contract.json", srcs = ["App.csproj", "App.cs"], project_outputs = {"App.csproj|" + framework: ["bin/Release/" + framework, "App.dll", "Exe"]})
    msbuild_graph_test(name = "smoke", graph = ":graph", project = "App.csproj", **runtime)
    if zstd:
        sdk_zstd(name = "sdk_zstd", archive = ":sdk", compressor = "sdk_zstd.py")
        native.filegroup(name = "sdk_zstd_provenance", srcs = [":sdk_zstd"], output_group = "provenance")
        sdk_layout(name = "layout_zstd", archive = ":sdk_zstd", **layout)
