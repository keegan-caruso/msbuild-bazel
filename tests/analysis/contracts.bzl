"""Exercise SDK and layout contracts through real Starlark actions."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:util.bzl", "testing_aspect")
load("//msbuild:defs.bzl", "MSBuildRuntimeInfo")
load("//msbuild/testing:defs.bzl", "DOTNET_ISOLATED_ENV", "bootstrap_native_packages", "bootstrap_project", "sdk_components", "sdk_runtime", "workspace_selection_args")
load("//tests/runtime:native_inputs.bzl", "native_toolchain_inputs")
load(":helpers.bzl", "action", "paths", "request")
load(":sdk_layout_subsets.bzl", "SDK_SUBSET_PLATFORM")

def _generated_windows_sdk_impl(ctx):
    root = ctx.label.name + "/"
    dotnet = ctx.actions.declare_file(root + "dotnet.exe")
    ctx.actions.write(dotnet, "", is_executable = True)
    files = [dotnet]
    for relative in ["host/fxr/mock", "shared/Microsoft.NETCore.App/mock", "sdk/11.0.101/space directory/reference file.dll"]:
        file = ctx.actions.declare_file(root + relative)
        ctx.actions.write(file, "")
        files.append(file)
    return [DefaultInfo(files = depset(files), executable = dotnet), OutputGroupInfo(dotnet = depset([dotnet]))]

_generated_windows_sdk = rule(implementation = _generated_windows_sdk_impl, executable = True)

def _bootstrap_impl(ctx):
    output = ctx.actions.declare_directory(ctx.label.name)
    bootstrap_project(ctx, ctx.file.dotnet, ctx.file.project, ctx.files.project, [output], "FixtureBootstrap", private_home = not ctx.attr.mapped, path_map = ctx.attr.mapped)
    return [DefaultInfo(files = depset([output]))]

_bootstrap = rule(
    implementation = _bootstrap_impl,
    attrs = {
        "dotnet": attr.label(allow_single_file = True, default = ":dotnet"),
        "project": attr.label(allow_single_file = True, default = ":App.csproj"),
        "mapped": attr.bool(),
    },
)

def _commands_impl(ctx):
    # The recording SDK substitutes only filesystem paths. Inspect the actual
    # registered commands without compiling the SDK or executing a fake tool.
    scripts = ["#!/usr/bin/env bash"]
    for target in ctx.attr.bootstraps:
        bootstrap = action(target, "FixtureBootstrap")
        command = bootstrap.argv[bootstrap.argv.index("-c") + 1]
        platform = "windows" if target.label.name.startswith("windows_") else "posix"
        if "uname" in command or bootstrap.env.get("rules_msbuild_platform") != platform:
            fail("Bootstrap must declare its platform without host detection")
        scripts.append("fixture_%s() (\nexport rules_msbuild_platform=%s\n%s\n)" % (target.label.name, platform, command))
    runtime = action(ctx.attr.runtime[0], "DotnetSdkRuntime")
    scripts.append("fixture_runtime() (\n%s\n)" % runtime.argv[runtime.argv.index("-c") + 1])
    packs = action(ctx.attr.packs[0], "SourcePackSdkLayout")
    scripts.append("fixture_packs() (\n%s\n)" % packs.argv[packs.argv.index("-c") + 1])
    scripts.append("check_environment() {\n" + "\n".join(["test \"$%s\" = '%s'" % (key, value) for key, value in DOTNET_ISOLATED_ENV.items()]) + "\n}")
    output = ctx.actions.declare_file(ctx.label.name + ".sh")
    ctx.actions.write(output, "\n\n".join(scripts) + "\n")
    return [DefaultInfo(files = depset([output]))]

_shell = transition(
    implementation = lambda settings, attr: {"//msbuild:native_helpers": False},
    inputs = [],
    outputs = ["//msbuild:native_helpers"],
)

_pack_platform = transition(
    implementation = lambda settings, attr: SDK_SUBSET_PLATFORM,
    inputs = [],
    outputs = SDK_SUBSET_PLATFORM.keys(),
)

_commands = rule(
    implementation = _commands_impl,
    attrs = {
        "bootstraps": attr.label_list(aspects = [testing_aspect]),
        "runtime": attr.label(aspects = [testing_aspect], cfg = _shell),
        "packs": attr.label(aspects = [testing_aspect], cfg = _pack_platform),
        "_allowlist_function_transition": attr.label(default = "@bazel_tools//tools/allowlists/function_transition_allowlist"),
    },
)

def _components(env, target):
    host = [file for file in target[DefaultInfo].files.to_list() if file.basename == "dotnet"][0]
    dotnet = struct(path = host.path, dirname = host.dirname)
    sdk = "sdk/11.0.101/"
    normal = ["host/fxr", "shared/Microsoft.NETCore.App/core.dll", sdk + "NuGet.Build.Tasks.dll", sdk + "Sdks/a.targets", "packs/Microsoft.NETCore.App.Ref/ref.dll", sdk + "DotnetTools/link-target"]
    compiler = sdk + "Roslyn/bincore/csc.dll"
    optional = ["templates/app.nupkg", sdk + "FSharp/fsc.dll", "packs/Microsoft.DotNet.ILCompiler/tool"]
    root = dotnet.dirname + "/"

    def classify(names):
        return sdk_components(dotnet, [dotnet] + [struct(path = root + path) for path in names], "11.0.101")

    def check(files, expected):
        env.expect.that_collection([f.path[len(root):] for f in files.to_list()]).contains_exactly(expected)

    muxer = struct(path = "dotnet", dirname = "")
    runtime = sdk_components(muxer, [muxer, struct(path = normal[0])], "11.0.101").runtime
    env.expect.that_collection([f.path for f in runtime.to_list()]).contains_exactly(["dotnet", normal[0]])

    sets = classify(normal + [compiler] + optional)
    check(sets.runtime, ["dotnet"] + normal[:2])
    check(sets.restore, ["dotnet"] + normal)
    check(sets.managed, ["dotnet"] + normal + [compiler])
    check(sets.parts.optional, optional)
    for path in ["sdk", sdk + "Roslyn", "shared", "packs", "unrecognized"]:
        sets = classify([path])
        check(sets.restore, ["dotnet", path])
        check(sets.managed, ["dotnet", path])

def _package_action(env, target):
    assembly = action(target, "MSBuildNativeToolchainPackages")
    env.expect.that_str(assembly.argv[0]).contains("tests/analysis/dotnet")
    env.expect.that_str(assembly.argv[1]).contains("tests/analysis/Runner.dll")
    env.expect.that_str(assembly.argv[2]).equals("native-toolchain-packages")

    # The decoder is only available on Linux execution platforms.
    decoder = assembly.env.get("RULES_MSBUILD_DEB_DECODER")
    declared = [file.path for file in assembly.inputs.to_list() if file.basename == "7zzs"]
    env.expect.that_collection(declared).contains_exactly([decoder] if decoder else [])
    return assembly

def _accounts(env, targets):
    sdk = request(targets.sdk_tools, ".json")
    env.expect.that_str(sdk["archiveFiles"]["etc/passwd"]).equals("root:x:0:0:root:/tmp:/bin/bash\nbuilder:x:1000:1000:Build user:/tmp:/bin/bash\n")
    env.expect.that_str(sdk["archiveFiles"]["etc/group"]).equals("root:x:0:\nbuilder:x:1000:\n")
    env.expect.that_str(sdk["archiveFiles"]["etc/nsswitch.conf"]).equals("passwd: files\ngroup: files\nhosts: files dns\n")
    env.expect.that_str(sdk["caCertificatesBundle"]).equals("etc/ssl/certs/ca-certificates.crt")
    env.expect.that_str(sdk["archiveSymlinks"]["usr/lib/ssl/cert.pem"]).equals("../../../etc/ssl/certs/ca-certificates.crt")
    env.expect.that_collection([f.path for f in targets.sdk.files.to_list()]).contains_exactly([sdk["archive"]])
    runtime = request(targets.runtime_tools, ".json")
    env.expect.that_bool("archiveFiles" in runtime or "caCertificatesBundle" in runtime or "usr/lib/ssl/cert.pem" in runtime["archiveSymlinks"]).equals(False)
    assembly = _package_action(env, targets.sdk_tools)
    env.expect.that_collection(paths(assembly.inputs)).contains_at_least(["tests/analysis/dotnet", "tests/analysis/Runner.dll"])

def _native_bootstrap(env, target):
    assembly = _package_action(env, target)
    payload = request(target, ".json")
    env.expect.that_dict(payload["archiveSymlinks"]).contains_exactly({"bin": "usr/bin"})
    env.expect.that_collection(payload["archiveEmptyDirs"]).contains_exactly(["source", "tmp"])
    bwrap = target[OutputGroupInfo].bwrap.to_list()[0]
    env.expect.that_collection([file.path for file in assembly.outputs.to_list()]).contains_exactly([payload["output"], payload["archive"], bwrap.path])
    env.expect.that_dict(payload["exportFiles"]).contains_exactly({"usr/bin/bwrap": bwrap.path})

def _selection_impl(ctx):
    tree = ctx.actions.declare_directory(ctx.label.name + ".tree")
    ctx.actions.run_shell(
        outputs = [tree],
        arguments = [tree.path, str(ctx.attr.projects)],
        command = """set -eu
for ((i=0; i<$2; ++i)); do
    mkdir -p "$1/workspace/p$i/nested"
    for j in {0..9}; do : > "$1/workspace/p$i/nested/f$j.dat"; done
done""",
    )
    selections = [("workspace/p%d/" % i, "A%d.dll" % i, "." if i == 0 else "out/%d" % i) for i in range(ctx.attr.projects)]
    selections.append(("workspace/p0/nested/", "Nested.dll", "out/nested"))
    args = workspace_selection_args(ctx, tree, selections, include_directories = ctx.attr.directories)
    output = ctx.actions.declare_file(ctx.label.name + ".jsonl")
    ctx.actions.run_shell(
        inputs = [tree],
        outputs = [output],
        arguments = [output.path, args],
        command = 'cp "${2#@}" "$1"',
    )

    # Independent oracle for ordering, overlapping prefixes, root destinations
    # and directory entries. The other file is Bazel's expanded real Args file.
    expected = []
    for index in list(range(ctx.attr.projects)) + ["nested"]:
        nested = index == "nested"
        destination = "." if index == 0 else "out/%s" % index
        if ctx.attr.directories:
            expected.append(json.encode({"source": "", "path": destination, "directory": True}))
        target = "" if index == 0 else destination + "/"
        folder = tree.path + "/workspace/" + ("p0/nested/" if nested else "p%s/" % index)
        assembly = "Nested.dll" if nested else "A%s.dll" % index
        expected.append(json.encode({"source": folder + assembly, "path": target + assembly}))
        for child in range(10):
            relative = ("" if nested else "nested/") + "f%s.dat" % child
            expected.append(json.encode({"source": folder + relative, "path": target + relative}))
    oracle = ctx.actions.declare_file(ctx.label.name + ".expected.jsonl")
    ctx.actions.write(oracle, "\n".join(expected) + "\n")
    return [DefaultInfo(files = depset([output])), OutputGroupInfo(expected = depset([oracle]))]

_selection = rule(
    implementation = _selection_impl,
    attrs = {"projects": attr.int(), "directories": attr.bool()},
)

def _windows_sdk_runtime(env, target):
    host = target[MSBuildRuntimeInfo]
    env.expect.that_str(host.entry_point).equals("dotnet.exe")
    env.expect.that_str(host.runtime_identifier).equals("win-x64")
    env.expect.that_str(host.runfiles_host.dotnet.basename).equals("dotnet.exe")
    runtime = action(target, "DotnetSdkRuntime")
    env.expect.that_bool(bool(runtime.args)).equals(True)
    env.expect.that_collection(runtime.argv).contains_at_least([
        host.runfiles_host.dotnet.dirname,
        host.directory.path,
        host.runfiles_host.dotnet.path,
    ])
    env.expect.that_bool(any([arg.endswith("space directory/reference file.dll") for arg in runtime.argv])).equals(True)
    command = runtime.argv[runtime.argv.index("-c") + 1]
    env.expect.that_str(command).contains('exec 3< "$1"')
    env.expect.that_str(command).contains("file=\"${file%$cr}\"")

def contract_tests(name):
    """Register analysis checks and fixtures consumed by the shell and layout tests.

    Args:
        name: SDK command manifest target.
    """
    _generated_windows_sdk(name = "windows_sdk", tags = ["manual"])
    native.filegroup(name = "windows_sdk_dotnet", srcs = [":windows_sdk"], output_group = "dotnet", tags = ["manual"])
    _bootstrap(name = "private_bootstrap", tags = ["manual"])
    _bootstrap(name = "mapped_bootstrap", mapped = True, tags = ["manual"])
    _bootstrap(name = "windows_private_bootstrap", dotnet = ":windows_sdk_dotnet", tags = ["manual"])
    _bootstrap(name = "windows_mapped_bootstrap", dotnet = ":windows_sdk_dotnet", mapped = True, tags = ["manual"])
    _commands(
        name = name,
        bootstraps = [":private_bootstrap", ":mapped_bootstrap", ":windows_private_bootstrap", ":windows_mapped_bootstrap"],
        runtime = ":fake_sdk_host",
        packs = ":sdk_subset_legacy_layout",
        visibility = ["//tests/suites:__pkg__"],
    )
    sdk_runtime(
        name = "windows_sdk_host",
        dotnet = ":windows_sdk_dotnet",
        files = ":windows_sdk",
        runtime_identifier = "win-x64",
        runtime_only = False,
        sdk_version = "11.0.101",
        tags = ["manual"],
        version = "11.0.0",
    )
    analysis_test(
        name = "windows_sdk_runtime",
        target = ":windows_sdk_host",
        config_settings = {str(Label("//msbuild:native_helpers")): False},
        impl = _windows_sdk_runtime,
    )
    analysis_test(name = "sdk_component_sets", target = ":sdk_files", impl = _components)
    for kind in ["sdk", "runtime"]:
        native_toolchain_inputs(name = kind + "_archive", packages = {}, architecture = "x64", sdk = kind == "sdk", tools_name = kind + "_tools", tags = ["manual"])
    analysis_test(name = "sdk_account_files", targets = {"sdk_tools": ":sdk_tools", "runtime_tools": ":runtime_tools", "sdk": ":sdk_archive"}, impl = _accounts)
    bootstrap_native_packages(
        name = "bootstrap_packages",
        packages = {},
        controller = ":fake_sdk",
        archive = True,
        archive_empty_dirs = ["source", "tmp"],
        archive_symlinks = {"bin": "usr/bin"},
        export_bwrap = True,
        tags = ["manual"],
    )
    analysis_test(name = "native_package_bootstrap", target = ":bootstrap_packages", impl = _native_bootstrap)
    _selection(name = "combined_layout", projects = 50, directories = True, tags = ["manual"])
    _selection(name = "large_layout", projects = 1000, tags = ["manual"])
    for layout in ["combined_layout", "large_layout"]:
        native.filegroup(name = layout + "_expected", srcs = [":" + layout], output_group = "expected", tags = ["manual"])
