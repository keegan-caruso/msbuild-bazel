"""Ordered shell/native graph arguments."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild/testing:defs.bzl", "SHELL_TOOLCHAIN", "run_staged_graph")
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
    toolchains = [SHELL_TOOLCHAIN, "//msbuild:toolchain_type"],
)

def _graph_args(env, target, direct, deferred, native, placeholder = False):
    info = target[_CommandInfo]
    build = action(target, "MSBuildGraph")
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

def deferred_command_tests(name):
    """Register fixed-position and empty-segment controls.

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
                },
                impl = lambda env, target, direct = direct, deferred = deferred, native = enabled, placeholder = case == "placeholder": _graph_args(env, target, direct, deferred, native, placeholder),
            )
