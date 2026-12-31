"""Source SDK extraction inventory and action contracts."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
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

def sdk_layout_tests(name):
    """Exercise the production rule using the analysis-only SDK and archive.

    Args:
        name: Test suite and target prefix.
    """
    tests = []

    def layout(case, files, omit, args, **kwargs):
        target = name + "_" + case
        sdk_layout(name = target, controller = ":fake_sdk", archive = ":command_archive", tags = ["manual"], **kwargs)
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
        sdk_layout(name = target, controller = ":fake_sdk", archive = ":command_archive", tags = ["manual"], **attrs)
        failure_test(target + "_test", ":" + target, message)
        tests.append(":" + target + "_test")
    native.test_suite(name = name, tests = tests, visibility = ["//tests/suites:__pkg__"])
