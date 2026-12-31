"""Ordered shell/native graph arguments and large SDK extraction inventories."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildRuntimeInfo")
load("//msbuild/source_sdk:source_action.bzl", "NativeDriverInfo", "sdk_layout", "sdk_zstd", "source_sdk")
load("//msbuild/testing:defs.bzl", "NATIVE_TOOLS", "SHELL_TOOLCHAIN", "run_staged_graph")
load(":helpers.bzl", "action", "request")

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
    run_staged_graph(ctx, struct(shared = False, cached = False, scope = None, selection = None), struct(
        tc = tc,
        args = args,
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
        "_staged_graph_template": attr.label(default = ":launcher-template.txt", allow_single_file = True),
    },
    toolchains = [NATIVE_TOOLS, SHELL_TOOLCHAIN, "//msbuild:toolchain_type"],
)

def _graph_args(env, target, direct, deferred, native, placeholder = False):
    info = target[_CommandInfo]
    build = action(target, "MSBuildGraph")
    env.expect.that_bool("RULES_MSBUILD_RELEASED_GRAPH_OUTPUT" in build.env).equals(False)
    expected = [("" if placeholder and index == 1 else info.source.path, "direct ' $path" + str(index)) for index in range(direct)]
    expected += [(info.tree.path if index == 0 else ("" if placeholder else info.source.path), "deferred ' $path" + str(index)) for index in range(deferred)]
    if native:
        data = request(target, ".graph-request.json")
        env.expect.that_str(json.encode([(row["source"], row["destination"]) for row in data["inputs"]])).equals(json.encode(expected))
    else:
        start = build.argv.index(info.source.path)

        # The runner occupies field 1; source/destination pairs follow all
        # twelve fixed fields, without expanding the staged directory root.
        fixed = build.argv[start - 1:start + 11]
        env.expect.that_str(json.encode(fixed[1:])).equals(json.encode([info.source.path, info.output.path, info.source.path, "Build", "0", "-", "action", "-", "0", "0", "-"]))
        env.expect.that_str(json.encode(build.argv[start + 11:])).equals(json.encode([value for pair in expected for value in pair]))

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
    env.expect.that_bool(bool(args[8])).equals(large)
    env.expect.that_int(len(args)).equals(11 if large else 9)
    if large:
        env.expect.that_bool(args[9].endswith("command_archive_input.nupkg")).equals(True)
        env.expect.that_str(args[10]).equals("overlay/space ' $destination")

def _zstd_tools(env, targets):
    compress = action(targets.archive, "SourceSdkZstd")
    extract = action(targets.layout, "SourceSdkLayout")
    env.expect.that_bool(compress.argv[0].endswith("/command_zstd_tool.sh")).equals(True)
    env.expect.that_str(extract.env["SDK_ZSTD"]).equals(compress.argv[0])
    env.expect.that_collection([file.path for file in extract.inputs.to_list()]).contains(compress.argv[0])

def _driver(ctx):
    directory = ctx.actions.declare_directory(ctx.label.name + "/driver root")
    ctx.actions.run_shell(outputs = [directory], arguments = [directory.path], command = 'mkdir -p "$1"')
    host = MSBuildRuntimeInfo(runfiles_host = struct(dotnet = ctx.file.dotnet, files = depset([ctx.file.dotnet])))
    return [DefaultInfo(files = depset([directory])), NativeDriverInfo(runtime = host, directory = directory)]

_driver_rule = rule(implementation = _driver, attrs = {"dotnet": attr.label(default = ":dotnet", allow_single_file = True)})

def _vmr_args(env, targets):
    build = action(targets.sdk, "SourceSdkAssemble")
    driver = targets.driver[NativeDriverInfo]
    groups = targets.sdk[OutputGroupInfo]
    reports = groups.evidence.to_list()
    outputs = targets.sdk[DefaultInfo].files.to_list() + groups.modes.to_list()
    env.expect.that_bool(build.argv[1].endswith(driver.directory.short_path + "/Driver.dll")).equals(True)
    expected = [driver.runtime.runfiles_host.dotnet.path, build.argv[1]]
    pins = [f.path for f in build.inputs.to_list() if f.basename == "debian-trixie.sha256"]
    env.expect.that_int(len(pins)).equals(1)
    expected += ["--worker", pins[0], targets.archive[DefaultInfo].files.to_list()[0].path, "build-native.sh", reports[0].path]
    expected += [file.path for file in outputs]
    expected += ["--bootstrap", targets.archive[DefaultInfo].files.to_list()[0].path, "--sdk-stage"]

    # The assembly stage uses the pinned compiler script; every preceding
    # component root occupies exactly one argument after its own flag.
    tail = build.argv[len(expected) + 1:]
    env.expect.that_str(json.encode(build.argv[:len(expected)])).equals(json.encode(expected))
    env.expect.that_bool(build.argv[len(expected)].endswith("/compiler.sh")).equals(True)
    env.expect.that_str(json.encode(tail)).equals(json.encode([value for file in groups.components.to_list() for value in ["--sdk-input", file.path]] + ["--sdk-product"]))

def deferred_command_tests(name):
    """Register fixed-position, empty-segment and tree-root controls.

    Args:
        name: Generated target name prefix.
    """
    for case, direct, deferred, absent in [("none", 2, 0, True), ("empty", 0, 0, False), ("direct", 2, 0, False), ("deferred", 0, 2, False), ("mixed", 2, 2, False), ("placeholder", 2, 2, False)]:
        target = name + "_" + case
        _graph_command_rule(name = target, direct = direct, deferred = deferred, absent = absent, placeholder = case == "placeholder", tags = ["manual"])
        for enabled in [False, True]:
            analysis_test(
                name = target + ("_native" if enabled else "_shell"),
                target = ":" + target,
                config_settings = {
                    "//command_line_option:extra_toolchains": [str(Label(":native_launcher_unified_" + rid)) for rid in ["osx", "linux_arm64", "linux_x64"]] if enabled else [],
                    str(Label("//msbuild:native_helpers")): False,
                },
                impl = lambda env, target, direct = direct, deferred = deferred, native = enabled, placeholder = case == "placeholder": _graph_args(env, target, direct, deferred, native, placeholder),
            )
    _archive_rule(name = "command_archive_input", tags = ["manual"])
    for group in ["archive", "package"]:
        native.filegroup(name = "command_" + group, srcs = [":command_archive_input"], output_group = group, tags = ["manual"])
    for large in [False, True]:
        target = name + "_sdk_" + ("large" if large else "empty")
        sdk_layout(
            name = target,
            archive = ":command_archive",
            sdk_version = "11.0.101" if large else "",
            sdk_files = ["file" + str(index) + ".props" for index in range(256)] if large else [],
            sdk_directories = ["DotnetTools", "FSharp"] if large else [],
            pack_names = ["Pack.A", "Pack.B"] if large else [],
            packages = {":command_package": "overlay/space ' $destination"} if large else {},
            tags = ["manual"],
        )
        analysis_test(name = target + "_test", target = ":" + target, impl = lambda env, target, large = large: _sdk_args(env, target, large))

    native.genrule(name = "command_zstd_tool", outs = ["command_zstd_tool.sh"], cmd = "touch $@", executable = True, tags = ["manual"])
    sdk_zstd(name = "command_zstd", archive = ":command_archive", compressor = ":command_zstd_tool", tags = ["manual"])
    sdk_layout(name = "command_zstd_layout", archive = ":command_zstd", compressor = ":command_zstd_tool", tags = ["manual"])
    analysis_test(name = name + "_zstd_tools", targets = {"archive": ":command_zstd", "layout": ":command_zstd_layout"}, impl = _zstd_tools)

    _driver_rule(name = "command_driver", tags = ["manual"])
    source_sdk(name = "command_vmr", driver = ":command_driver", sources = ":command_archive", bootstrap = ":command_archive", split_fsharp = True, stages = [Label("//msbuild/source_sdk:runtime.sh"), Label("//msbuild/source_sdk:compiler.sh")], tags = ["manual"])
    analysis_test(
        name = name + "_vmr",
        targets = {"sdk": ":command_vmr", "driver": ":command_driver", "archive": ":command_archive"},
        config_settings = {"//command_line_option:extra_execution_platforms": [str(Label("//msbuild/source_native:source_build_platform"))]},
        impl = _vmr_args,
    )
