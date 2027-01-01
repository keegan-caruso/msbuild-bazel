"""Inspect the real qualification macro's declarations without building an SDK."""

load("@rules_testing//lib:unit_test.bzl", "unit_test")
load("//tests/source_sdk:sdk_declarations.bzl", "sdk_targets")

_PACKS = [
    "Microsoft.AspNetCore.App.Ref",
    "Microsoft.AspNetCore.App.Runtime.debian.13-arm64",
    "Microsoft.NETCore.App.Host.debian.13-arm64",
    "Microsoft.NETCore.App.Ref",
    "Microsoft.NETCore.App.Runtime.NativeAOT.debian.13-arm64",
    "Microsoft.NETCore.App.Runtime.debian.13-arm64",
    "runtime.debian.13-arm64.Microsoft.DotNet.ILCompiler",
]
_AOT = [_PACKS[4], _PACKS[6]]

def _check(env, targets, managed, zstd, labels):
    def text(target, attribute, expected):
        env.expect.that_str(str(targets[target][attribute])).equals(labels[expected] if expected.startswith("@") else expected)

    text("sdk", "actual", "@producer//:archive")
    env.expect.that_collection(targets["evidence"]["srcs"]).contains_exactly([labels["@producer//:layout"]])
    text("evidence", "output_group", "profile")
    text("smoke", "graph", ":graph")
    text("graph", "contract", ":app-contract.json")
    env.expect.that_collection(targets["graph"]["project_outputs"].keys()).contains_exactly(["App.csproj|net11.0"])
    text("smoke", "runtime_host", ":stripped_console_runtime")
    text("stripped_console_runtime", "runtime", ":console_runtime")
    text("console_runtime", "files", ":core_layout")
    env.expect.that_collection(targets["core_layout"]["srcs"]).contains_exactly([":core_files"])
    text("core_files", "output_group", "core_runtime")
    text("managed_layout", "output_group", "managed")
    env.expect.that_bool(targets["layout"]["split_frameworks"]).equals(True)
    env.expect.that_bool(targets["layout"]["managed_only"]).equals(managed)
    env.expect.that_collection(targets["layout"]["pack_names"]).contains_exactly(_PACKS)
    env.expect.that_collection(targets["layout"]["native_aot_packs"]).contains_exactly(_AOT)
    for name in ["layout", "stripped_console_runtime"] + (["full_layout"] if managed else []) + (["sdk_zstd", "layout_zstd"] if zstd else []):
        if name != "stripped_console_runtime":
            text(name, "controller", "@producer//:controller")
        env.expect.that_collection(targets[name]["exec_compatible_with"]).contains_exactly([labels["@platforms//os:linux"], labels["@platforms//cpu:aarch64"]])
    for name, layout, dotnet in [("produced", ":full_layout" if managed else ":layout", ":full_dotnet" if managed else ":dotnet"), ("produced_managed", ":managed_layout", ":dotnet")]:
        env.expect.that_collection(targets[name + "_files"]["srcs"]).contains_exactly([layout])
        text(name + "_files", "dotnet", dotnet)
        text(name + "_toolchain", "sdk_version", "11.0.101")
        text(name + "_toolchain", "runtime_version", "11.0.1")
        text(name + "_toolchain", "runtime_identifier", "linux-arm64")
    env.expect.that_bool("produced_managed_native_runtime_registered" in targets).equals(True)
    if managed:
        env.expect.that_collection(targets["managed_layout"]["srcs"]).contains_exactly([":layout"])
        text("full_layout", "archive", ":sdk")
        env.expect.that_bool(targets["full_layout"]["managed_only"]).equals(False)
    text("layout", "archive", ":sdk")
    env.expect.that_bool("sdk_zstd" in targets).equals(zstd)
    env.expect.that_bool("layout_zstd" in targets).equals(zstd)
    env.expect.that_bool("zstd_tool" in targets).equals(zstd)
    if zstd:
        text("zstd_tool", "actual", "@zstd//:zstd_cli")
        text("layout_zstd", "archive", ":sdk_zstd")
        text("sdk_zstd_provenance", "output_group", "provenance")
        text("sdk_zstd", "compressor", ":zstd_tool")
        text("layout_zstd", "compressor", ":zstd_tool")
        env.expect.that_bool(targets["layout_zstd"]["managed_only"]).equals(False)

def sdk_declaration_test(name, managed = False, zstd = False):
    """Expand the production macro in an isolated package and test its real rules.

    Args:
        name: Unit test name.
        managed: Extract the managed compiler closure.
        zstd: Declare the optional compressed archive path.
    """
    sdk_targets(
        sdk_version = "11.0.101",
        runtime_version = "11.0.1",
        layout = dict(split_frameworks = True, sdk_version = "11.0.101", sdk_files = ["MSBuild.dll"], sdk_directories = ["Roslyn"], pack_names = _PACKS, native_aot_packs = _AOT),
        managed_only = managed,
        zstd = zstd,
    )
    targets = native.existing_rules()
    labels = {label: str(native.package_relative_label(label)) for label in [
        "@zstd//:zstd_cli",
        "@producer//:archive",
        "@producer//:layout",
        "@producer//:controller",
        "@platforms//os:linux",
        "@platforms//cpu:aarch64",
    ]}
    unit_test(name = name, impl = lambda env: _check(env, targets, managed, zstd, labels))
