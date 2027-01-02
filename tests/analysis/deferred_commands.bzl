"""Ordered graph arguments and large SDK extraction inventories."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild/source_sdk:source_action.bzl", "sdk_layout", "sdk_zstd", "source_sdk")
load("//msbuild/testing:internal.bzl", "run_staged_graph")
load(":helpers.bzl", "action", "expose_output_groups", "failure_test", "request")

_CommandInfo = provider("Files used by the graph command fixture.", fields = ["source", "tree", "output"])

def _graph_command(ctx):
    tc = ctx.toolchains["//msbuild:toolchain_type"]
    source = ctx.actions.declare_file(ctx.label.name + "/space ' $source.txt")
    tree = ctx.actions.declare_directory(ctx.label.name + "/tree root")
    ctx.actions.write(source, "")
    ctx.actions.run_shell(outputs = [tree], arguments = [tree.path], command = 'mkdir -p "$1"')
    output = ctx.actions.declare_file(ctx.label.name + ".result")
    direct = [{"source": "" if ctx.attr.placeholder and index == 1 else source, "destination": "direct ' $path" + str(index)} for index in range(ctx.attr.direct)]
    rows = [(tree if index == 0 else (None if ctx.attr.placeholder else source), "deferred ' $path" + str(index)) for index in range(ctx.attr.deferred)]
    args = {
        "dotnet": tc.dotnet.path,
        "runner": source.path,
        "output": output.path,
        "contract": source.path,
        "target": "Build",
        "prepare": False,
        "prepared": None,
        "retain": False,
        "plan": None,
        "inputs": direct,
    }
    run_staged_graph(ctx, struct(restore_mode = "inline", scope = None, selection = None), struct(
        tc = tc,
        args = args,
        graph_args = [],
        inputs = depset([source, tree]),
        tools = depset([tc.dotnet]),
        outputs = [output],
        unused = None,
        env = {},
        resources = None,
        prepare = False,
        source_staging = None if ctx.attr.absent else depset(rows),
        package_staging = None,
    ))
    return [DefaultInfo(files = depset([output])), _CommandInfo(source = source, tree = tree, output = output)]

_graph_command_rule = rule(
    implementation = _graph_command,
    attrs = {
        "direct": attr.int(),
        "deferred": attr.int(),
        "absent": attr.bool(),
        "placeholder": attr.bool(),
        "partition_contracts": attr.label(),
    },
    toolchains = [Label("@rules_shell//shell:toolchain_type"), "//msbuild:toolchain_type"],
)

def _graph_args(env, target, direct, deferred, placeholder = False):
    info = target[_CommandInfo]
    build = action(target, "MSBuildGraph")
    expected = [("" if placeholder and index == 1 else info.source.path, "direct ' $path" + str(index)) for index in range(direct)]
    expected += [(info.tree.path if index == 0 else ("" if placeholder else info.source.path), "deferred ' $path" + str(index)) for index in range(deferred)]
    data = request(target, ".graph-request.json")
    env.expect.that_str(json.encode([(row["source"], row["destination"]) for row in data["inputs"]])).equals(json.encode(expected))
    env.expect.that_str(data["runner"]).equals(info.source.path)
    env.expect.that_str(data["output"]).equals(info.output.path)
    env.expect.that_str(build.argv[-2]).equals("graph")
    env.expect.that_int(len(build.argv)).equals(4)
    env.expect.that_str(build.argv[0]).contains("dotnet")
    env.expect.that_str(build.argv[1]).contains("Runner.dll")
    env.expect.that_collection([file.path for file in build.inputs.to_list()]).contains_at_least([build.argv[0], build.argv[1], build.argv[3]])

def _archive(ctx):
    archive = ctx.actions.declare_file(ctx.label.name + ".tar.gz")
    package = ctx.actions.declare_file(ctx.label.name + ".nupkg")
    ctx.actions.write(archive, "")
    ctx.actions.write(package, "")
    return [DefaultInfo(files = depset([archive, package])), OutputGroupInfo(archive = depset([archive]), package = depset([package]))]

_archive_rule = rule(implementation = _archive)

def _sdk_args(env, target, large):
    build = action(target, "SourceSdkLayout")
    archive = [file for file in build.inputs.to_list() if file.basename.endswith(".tar.gz")][0]
    args = build.argv[build.argv.index(archive.path):]
    env.expect.that_str(args[2]).equals("full")
    env.expect.that_str(args[3]).equals("Pack.A Pack.B" if large else "")
    env.expect.that_str(args[4]).equals("11.0.101" if large else "")
    env.expect.that_str(args[5]).equals(" ".join(["file" + str(index) + ".props" for index in range(256)]) if large else "")
    env.expect.that_str(args[6]).equals("DotnetTools FSharp" if large else "")
    env.expect.that_str(args[7]).equals("")
    env.expect.that_str(args[8]).equals("")
    env.expect.that_bool(build.argv[1].endswith("/SourceTools.dll")).equals(True)
    env.expect.that_str(build.argv[2]).equals("sdk-layout")
    env.expect.that_int(len(args)).equals(11 if large else 9)
    if large:
        env.expect.that_bool(args[9].endswith("command_archive_input.nupkg")).equals(True)
        env.expect.that_str(args[10]).equals("overlay/space ' $destination")

def _zstd_tools(env, targets):
    compress = action(targets.archive, "SourceSdkZstd")
    extract = action(targets.layout, "SourceSdkLayout")
    tool = compress.argv[-4]
    env.expect.that_str(compress.argv[-5]).equals("sdk-zstd")
    env.expect.that_bool(tool.endswith("/command_zstd_tool.sh")).equals(True)
    env.expect.that_str(extract.env["SDK_ZSTD"]).equals(tool)
    for step in [compress, extract]:
        env.expect.that_collection([file.path for file in step.inputs.to_list()]).contains(tool)

def _vmr_args(env, targets):
    for sdk, split in [(targets.sdk, True), (targets.combined, False)]:
        components = ["runtime", "compiler", "sdkdeps", "aspnetcore"] + (["fsharp"] if split else [])
        groups = sdk[OutputGroupInfo]
        env.expect.that_collection([f.basename for f in groups.component_compiler.to_list()]).contains_exactly(["compiler", "sdkdeps"])
        env.expect.that_collection([f.basename for f in groups.component_aspnetcore.to_list()]).contains_exactly(["aspnetcore"])
        env.expect.that_bool(hasattr(groups, "component_fsharp")).equals(split)
        expected = {
            "SourceSdkComponentRuntime": ("runtime", ["runtime.tar"], []),
            "SourceSdkComponentCompiler": ("compiler" if split else "combined", ["compiler.tar"] if split else ["compiler.tar", "fsharp.tar"], ["runtime"]),
            "SourceSdkComponentAspnetcore": ("aspnetcore", ["aspnetcore.tar"], ["runtime", "compiler"]),
            "SourceSdkAssemble": ("assemble", ["windowsdesktop.tar"], components),
        }
        if split:
            expected["SourceSdkComponentFsharp"] = ("fsharp", ["fsharp.tar"], ["runtime"])
        for mnemonic, (component, parts, previous) in expected.items():
            step = action(sdk, mnemonic)
            index = step.argv.index("--stage")
            env.expect.that_str(step.argv[index + 2]).equals(component)
            env.expect.that_str(step.argv[index + 1].split("/")[-1]).equals("runtime.sh" if component == "runtime" else "compiler.sh")
            scratch = {"SourceSdkComponentCompiler": "compiler", "SourceSdkComponentAspnetcore": "aspnetcore"} if split else {}
            env.expect.that_str(step.env["RULES_MSBUILD_SDK_SCRATCH"]).equals(scratch.get(mnemonic, "vmr"))
            env.expect.that_collection([f.basename for f in step.inputs.to_list()]).contains("scratch.sh")
            files = [f for f in step.inputs.to_list() if f.basename.endswith(".tar")]
            env.expect.that_collection([f.basename for f in files]).contains_exactly(parts)
            trees = [f.basename for f in step.inputs.to_list() if f.is_directory]
            env.expect.that_collection(trees).contains_exactly(previous)
            paths = [step.argv[i + 1] for i, arg in enumerate(step.argv) if arg == "--source-part"]
            env.expect.that_collection(paths).contains_exactly([f.path for f in files])

    build = action(targets.sdk, "SourceSdkAssemble")
    groups = targets.sdk[OutputGroupInfo]
    reports = groups.evidence.to_list()
    outputs = targets.sdk[DefaultInfo].files.to_list() + groups.modes.to_list()
    inputs = [file.path for file in build.inputs.to_list()]
    env.expect.that_collection(inputs).not_contains("tests/analysis/shared/Microsoft.NETCore.App/mock")
    env.expect.that_collection(inputs).not_contains("tests/analysis/sdk.txt")
    workers = [path for path in inputs if path.endswith("msbuild/source_native/build.sh")]
    pins = [path for path in inputs if path.endswith("msbuild/source_native/debian-trixie.sha256")]
    stages = [path for path in inputs if path.endswith("/compiler.sh")]
    for files in [workers, pins, stages]:
        env.expect.that_int(len(files)).equals(1)

    # Each predecessor tree occupies one argument, even before its contents exist.
    archive = targets.archive[DefaultInfo].files.to_list()[0].path
    desktop = [path for path in inputs if path.endswith("/windowsdesktop.tar")][0]
    expected = [workers[0], pins[0], "/etc/rules-msbuild-toolchain.json", archive, reports[0].path, "sdk", archive, "--source-part", desktop, "--stage", stages[0], "assemble"]
    expected += [value for file in groups.components.to_list() for value in ["--input", file.path]]
    expected += [file.path for file in outputs]
    env.expect.that_str(json.encode(build.argv[build.argv.index(workers[0]):])).equals(json.encode(expected))

def deferred_command_tests(name):
    """Register fixed-position, empty-segment and tree-root controls.

    Args:
        name: Generated target name prefix.
    """
    for case, direct, deferred, absent in [("none", 2, 0, True), ("empty", 0, 0, False), ("direct", 2, 0, False), ("deferred", 0, 2, False), ("mixed", 2, 2, False), ("placeholder", 2, 2, False)]:
        target = name + "_" + case
        _graph_command_rule(name = target, direct = direct, deferred = deferred, absent = absent, placeholder = case == "placeholder", tags = ["manual"])
        analysis_test(
            name = target + "_managed",
            target = ":" + target,
            impl = lambda env, target, direct = direct, deferred = deferred, placeholder = case == "placeholder": _graph_args(env, target, direct, deferred, placeholder),
        )
    _archive_rule(name = "command_archive_input", tags = ["manual"])
    expose_output_groups("command_archive_input", ["archive", "package"], prefix = "command")
    for large in [False, True]:
        target = name + "_sdk_" + ("large" if large else "empty")
        sdk_layout(
            name = target,
            archive = ":command_archive",
            controller = ":fake_controller",
            sdk_version = "11.0.101" if large else "",
            sdk_files = ["file" + str(index) + ".props" for index in range(256)] if large else [],
            sdk_directories = ["DotnetTools", "FSharp"] if large else [],
            pack_names = ["Pack.A", "Pack.B"] if large else [],
            packages = {":command_package": "overlay/space ' $destination"} if large else {},
            tags = ["manual"],
        )
        analysis_test(name = target + "_test", target = ":" + target, impl = lambda env, target, large = large: _sdk_args(env, target, large))

    native.genrule(name = "command_zstd_tool", outs = ["command_zstd_tool.sh"], cmd = "touch $@", executable = True, tags = ["manual"])
    sdk_zstd(name = "command_zstd", controller = ":fake_controller", archive = ":command_archive", compressor = ":command_zstd_tool", tags = ["manual"])
    sdk_layout(name = "command_zstd_layout", controller = ":fake_controller", archive = ":command_zstd", compressor = ":command_zstd_tool", tags = ["manual"])
    sdk_layout(name = "command_missing_zstd", controller = ":fake_controller", archive = ":command_zstd", tags = ["manual"])
    failure_test(name + "_missing_zstd", ":command_missing_zstd", "requires a declared compressor")
    sdk_layout(name = "command_extra_zstd", controller = ":fake_controller", archive = ":command_archive", compressor = ":command_zstd_tool", tags = ["manual"])
    failure_test(name + "_extra_zstd", ":command_extra_zstd", "only valid for a .tar.zst SDK")
    analysis_test(name = name + "_zstd_tools", targets = {"archive": ":command_zstd", "layout": ":command_zstd_layout"}, impl = _zstd_tools)

    native.genrule(
        name = "command_parts",
        outs = ["command_parts/" + part + ".tar" for part in ["runtime", "compiler", "fsharp", "aspnetcore", "windowsdesktop"]],
        cmd = "touch $(OUTS)",
        tags = ["manual"],
    )
    for target, split in [("command_vmr", True), ("command_combined", False)]:
        source_sdk(
            name = target,
            sources = ":command_archive",
            bootstrap = ":command_archive",
            component_sources = ":command_parts",
            split_fsharp = split,
            stages = [Label("//msbuild/source_sdk:runtime.sh"), Label("//msbuild/source_sdk:compiler.sh")],
            tags = ["manual"],
        )
    analysis_test(
        name = name + "_vmr",
        targets = {"sdk": ":command_vmr", "combined": ":command_combined", "archive": ":command_archive"},
        config_settings = {"//command_line_option:extra_execution_platforms": [str(Label("//msbuild/source_native:source_build_platform"))]},
        impl = _vmr_args,
    )
