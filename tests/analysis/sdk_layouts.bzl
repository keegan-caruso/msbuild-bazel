"""Source SDK extraction inventory and action contracts."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildLayoutInfo", "MSBuildProductInfo", "MSBuildRuntimeInfo", "msbuild_layout")
load("//msbuild/source_sdk:runtime_views.bzl", "source_runtime_views")
load("//msbuild/source_sdk:source_action.bzl", "sdk_layout")
load(":helpers.bzl", "action", "failure_test")

_SDK = "sdk/11.0.100/"
_TOOLS = ["DotnetTools", "FSharp", "Roslyn"]
_SHARED = ["shared/Microsoft.NETCore.App", "shared/Microsoft.AspNetCore.App"]
_COMMON = ["dotnet", "dnx", "LICENSE.txt", "ThirdPartyNotices.txt", "host", "sdk-manifests", "templates", "library-packs", "metadata"]

def _check(env, target, files, omit, args):
    build = action(target, "SourceSdkLayout")
    groups = target[OutputGroupInfo]

    def names(outputs):
        return [f.path.removeprefix(build.argv[-8] + "/") for f in outputs.to_list()]

    expected = _COMMON + files
    env.expect.that_collection(names(build.outputs)).contains_exactly(expected)
    env.expect.that_collection(names(target[DefaultInfo].files)).contains_exactly(expected)
    env.expect.that_collection(names(groups.managed)).contains_exactly([f for f in expected if f not in omit])
    env.expect.that_str(json.encode(build.argv[-7:])).equals(json.encode(args))
    if args[0] == "split":
        env.expect.that_collection(names(groups.core_runtime)).contains_exactly(["dotnet", "host", _SHARED[0]])

def _runtime_views(env, targets, rid):
    source = targets.source[MSBuildLayoutInfo].directory
    for host, layout, frameworks in [
        (targets.core, targets.core_layout, ["Microsoft.NETCore.App"]),
        (targets.web, targets.web_layout, ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"]),
    ]:
        step = action(layout, "SourceRuntimeFramework")
        env.expect.that_collection(step.inputs.to_list()).contains_exactly([source])
        env.expect.that_collection(step.argv[-len(frameworks):]).contains_exactly(frameworks)
        runtime = host[MSBuildRuntimeInfo]
        env.expect.that_collection(runtime.files.to_list()).contains_exactly([layout[MSBuildLayoutInfo].directory])
        env.expect.that_collection(host[MSBuildProductInfo].frameworks).contains_exactly(frameworks)
        env.expect.that_str(runtime.product.runtime_identifier).equals(rid)
    jit = action(targets.jit, "Symlink")
    env.expect.that_collection(jit.inputs.to_list()).contains_exactly([targets.source[MSBuildLayoutInfo].static_files["shared/Microsoft.NETCore.App/11.0.1/libclrjit.so"]])
    for target, path in [
        (targets.system, "shared/Microsoft.NETCore.App/11.0.1/libSystem.Native.so"),
        (targets.fxr, "host/fxr/11.0.1/libhostfxr.so"),
    ]:
        step = action(target, "SourceRuntimeLibrary")
        env.expect.that_str(step.argv[-2]).equals(path)
        env.expect.that_collection([f.basename for f in target[DefaultInfo].files.to_list()]).contains_exactly([path.split("/")[-1]])

def _runtime_test(name, rid, arch):
    source_runtime_views(
        name = name,
        layout = ":runtime_views_input",
        testonly = True,
        rid = rid,
        native_libraries = ["libSystem.Native.so", "libhostfxr.so", "libclrjit.so"],
        tags = ["manual"],
    )
    analysis_test(
        name = name + "_test",
        targets = {
            "source": ":runtime_views_input",
            "registered": ":" + name + "_core_registered",
            "core": ":" + name + "_core",
            "core_layout": ":" + name + "_core_layout",
            "web": ":" + name + "_aspnetcore",
            "web_layout": ":" + name + "_aspnetcore_layout",
            "system": ":" + name + "_libSystem.Native.so",
            "fxr": ":" + name + "_libhostfxr.so",
            "jit": ":" + name + "_libclrjit.so",
        },
        impl = lambda env, targets: _runtime_views(env, targets, rid),
        config_settings = {"//command_line_option:platforms": str(Label("//containers:linux_" + arch))},
    )

def sdk_layout_tests(name):
    """Exercise the production rule using the analysis-only SDK and archive.

    Args:
        name: Test suite and target prefix.
    """
    tests = []
    msbuild_layout(name = "runtime_views_input", paths = {"dotnet": "dotnet", "sdk.txt": "shared/Microsoft.NETCore.App/11.0.1/libclrjit.so"}, tags = ["manual"])
    for rid, arch in [("linux-x64", "amd64"), ("linux-arm64", "arm64")]:
        prefix = name + "_runtime_" + arch
        _runtime_test(prefix, rid, arch)
        tests.append(":" + prefix + "_test")

    def layout(case, files, omit, args, **kwargs):
        target = name + "_" + case
        sdk_layout(name = target, controller = ":fake_controller", archive = ":command_archive", tags = ["manual"], **kwargs)
        analysis_test(name = target + "_test", target = ":" + target, impl = lambda env, t: _check(env, t, files, omit, args))
        tests.append(":" + target + "_test")

    layout("default", ["sdk", "shared", "packs"], [], ["full", "", "", "", "", "", ""])
    layout(
        "packs",
        ["sdk", "shared", "packs/Ref", "packs/Runtime", "packs/NativeAOT", "packs/ILCompiler"],
        ["packs/NativeAOT", "packs/ILCompiler"],
        ["full", "Ref Runtime NativeAOT ILCompiler", "", "", "", "", ""],
        pack_names = ["Ref", "Runtime", "NativeAOT", "ILCompiler"],
        native_aot_packs = ["NativeAOT", "ILCompiler"],
    )
    for case in ["full", "managed", "lean"]:
        keep = case == "lean"
        omit = ["packs/AOT", _SDK + "FSharp"] + ([] if keep else [_SDK + "DotnetTools"])
        layout(
            case,
            _SHARED + ["packs/Ref", "packs/AOT"] + [_SDK + f for f in _TOOLS + ["MSBuild.dll", ".version"]],
            omit,
            ["split", "Ref AOT", "11.0.100", "MSBuild.dll .version", "DotnetTools FSharp Roslyn", "" if case == "full" else " ".join(omit), "task.dll" if keep else ""],
            split_frameworks = True,
            sdk_version = "11.0.100",
            sdk_files = ["MSBuild.dll", ".version"],
            sdk_directories = _TOOLS,
            pack_names = ["Ref", "AOT"],
            native_aot_packs = ["AOT"],
            managed_only = case != "full",
            keep_dotnet_tools = keep,
            lean_format_exclusions = ["task.dll"] if keep else [],
        )

    invalid = [("Invalid SDK layout path component", dict(pack_names = [bad])) for bad in ["../bad", "two names", "wild*", "wild?", "wild[set]", "tab\tname"]]
    invalid += [
        ("Pack names must be unique", dict(pack_names = ["Ref", "Ref"])),
        ("NativeAOT packs must be declared", dict(pack_names = ["Ref"], native_aot_packs = ["missing"])),
        ("managed_only requires the pinned SDK inventory", dict(managed_only = True)),
        ("Lean extraction requires", dict(lean_format_exclusions = ["task.dll"])),
        ("must be supplied together", dict(sdk_files = ["file"])),
        ("must be supplied together", dict(sdk_version = "11.0.100")),
        ("Invalid SDK layout path component", dict(sdk_version = "../11", sdk_directories = _TOOLS)),
        ("Invalid SDK layout path component", dict(sdk_version = "11.0.100", sdk_files = ["bad/name"], sdk_directories = _TOOLS)),
        ("SDK inventory names must be unique", dict(sdk_version = "11.0.100", sdk_files = ["FSharp"], sdk_directories = _TOOLS)),
        ("must include directory FSharp", dict(sdk_version = "11.0.100", sdk_directories = ["DotnetTools"])),
    ]
    for index, (message, attrs) in enumerate(invalid):
        target = name + "_invalid_" + str(index)
        sdk_layout(name = target, controller = ":fake_controller", archive = ":command_archive", tags = ["manual"], **attrs)
        failure_test(target + "_test", ":" + target, message)
        tests.append(":" + target + "_test")
    native.test_suite(name = name, tests = tests, visibility = ["//tests/suites:__pkg__"])
