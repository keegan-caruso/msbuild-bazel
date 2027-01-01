"""Targets for the source SDK archive qualification workspace."""

load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_test", "msbuild_sdk")

# Copied into the qualification workspace, matching its existing runtime binding.
# buildifier: disable=bzl-visibility
load("@rules_msbuild//msbuild/private:sdk_bootstrap.bzl", "sdk_runtime")

# buildifier: disable=bzl-visibility
load("@rules_msbuild//msbuild/private:sdk_layout_files.bzl", "sdk_file_layout")

# buildifier: disable=bzl-visibility
load("@rules_msbuild//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS")
load("@rules_msbuild//msbuild/source_sdk:source_action.bzl", "sdk_layout", "sdk_zstd")
load(":runtime_strip.bzl", "stripped_runtime")

# The qualification and benchmark commands share these fixed target names.
# buildifier: disable=unnamed-macro
def sdk_targets(sdk_version, runtime_version, layout, managed_only = False, zstd = False, rid = "linux-arm64"):
    """Exercise SDK archive extraction against the public Debian producer.

    Args:
        sdk_version: Produced SDK identity.
        runtime_version: Produced runtime identity.
        layout: Qualified split-layout inventory.
        managed_only: Extract the managed compiler closure and retain a full SDK target.
        zstd: Declare optional lossless recompression and extraction outputs.
        rid: Runtime identifier of the Linux producer.
    """

    # A direct controller label bypasses the SDK registration's execution constraints.
    layout = dict(layout, controller = "@producer//:controller", exec_compatible_with = SDK_PLATFORMS[rid])
    framework = "net" + sdk_version.split(".")[0] + ".0"
    native.alias(name = "sdk", actual = "@producer//:archive")
    native.filegroup(name = "evidence", srcs = ["@producer//:layout"], output_group = "profile")
    sdk_layout(name = "layout", archive = ":sdk", **dict(layout, **({"managed_only": True} if managed_only else {})))
    native.filegroup(name = "dotnet", srcs = [":layout"], output_group = "dotnet")
    if managed_only:
        sdk_layout(name = "full_layout", archive = ":sdk", **layout)
        native.filegroup(name = "full_dotnet", srcs = [":full_layout"], output_group = "dotnet")
    identity = dict(sdk_version = sdk_version, runtime_version = runtime_version, runtime_identifier = rid)
    msbuild_sdk(name = "produced", dotnet = ":full_dotnet" if managed_only else ":dotnet", files = [":full_layout" if managed_only else ":layout"], declared_layout = True, **identity)
    native.filegroup(name = "core_files", srcs = [":layout"], output_group = "core_runtime")
    sdk_file_layout(name = "core_layout", dotnet = ":dotnet", srcs = [":core_files"])
    sdk_runtime(name = "console_runtime", dotnet = ":dotnet", files = ":core_layout", runtime_only = True, runtime_identifier = rid, version = runtime_version)
    stripped_runtime(
        name = "stripped_console_runtime",
        runtime = ":console_runtime",
        exec_compatible_with = layout["exec_compatible_with"],
    )
    native.filegroup(name = "managed_layout", srcs = [":layout"], output_group = "managed")
    msbuild_sdk(name = "produced_managed", dotnet = ":dotnet", files = [":managed_layout"], share_native_runtime = True, **identity)
    msbuild_graph(name = "graph", contract = "app-contract.json", srcs = ["App.csproj", "App.cs"], project_outputs = {"App.csproj|" + framework: ["bin/Release/" + framework, "App.dll", "Exe"]})
    msbuild_graph_test(name = "smoke", graph = ":graph", project = "App.csproj", runtime_host = ":stripped_console_runtime")
    if zstd:
        native.alias(name = "zstd_tool", actual = "@zstd//:zstd_cli")
        sdk_zstd(
            name = "sdk_zstd",
            archive = ":sdk",
            compressor = ":zstd_tool",
            controller = layout["controller"],
            exec_compatible_with = layout["exec_compatible_with"],
        )
        native.filegroup(name = "sdk_zstd_provenance", srcs = [":sdk_zstd"], output_group = "provenance")
        sdk_layout(name = "layout_zstd", archive = ":sdk_zstd", compressor = ":zstd_tool", **layout)
