"""Shared graph fixtures, inputs and execution policy."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildBindingInfo", "MSBuildLayoutInfo", "msbuild_graph_output", "msbuild_layout", "msbuild_nuget_package", "msbuild_package_lock", "msbuild_tool")
load("//msbuild:graph.bzl", "graph_restore_rule", "msbuild_graph_generated")
load("//msbuild/testing:defs.bzl", "msbuild_graph")
load(":graph_coverage.bzl", "coverage_tests")
load(":graph_layouts.bzl", "layouts_tests")
load(":graph_partitions.bzl", "partitions_tests")
load(":graph_publication.bzl", "publication_tests")
load(":graph_sdk.bzl", "sdk_tests")
load(":helpers.bzl", "action", "failure_test", "paths", "request")

def _inputs(env, targets):
    for step in [action(targets.package, "MSBuildNugetExtract"), action(targets.layout, "MSBuildLayout")]:
        env.expect.that_str(step.env["LANG"]).equals("C.UTF-8")
        env.expect.that_str(step.env["TZ"]).equals("UTC")
    build = action(targets.graph, "MSBuildGraph")
    env.expect.that_collection(paths(targets.graph[OutputGroupInfo].runner)).contains_exactly(["tests/analysis/Runner.dll"])
    env.expect.that_collection(paths(build.inputs)).contains_at_least(["tests/analysis/App.csproj", "tests/analysis/Source.cs", "tests/analysis/contract.json", "tests/analysis/sdk.txt"])
    env.expect.that_collection(build.argv).contains("0")

    # Archives are staged by Restore; the validation action must remain required
    # without exposing its expanded package tree as a graph input.
    env.expect.that_collection(paths(build.inputs)).contains_at_least(["tests/analysis/fixture.nupkg", "tests/analysis/package.validated.json"])
    env.expect.that_collection(paths(build.inputs)).not_contains("tests/analysis/package.package")
    env.expect.that_collection(paths(build.inputs)).contains("tests/analysis/tree/bin")
    env.expect.that_str(targets.tool[MSBuildBindingInfo].tool.entry_point).equals("Tasks.dll")
    env.expect.that_str(targets.tool[MSBuildBindingInfo].tool.directory.short_path).equals(targets.layout[MSBuildLayoutInfo].directory.short_path)
    env.expect.that_str(targets.tool[MSBuildBindingInfo].property_name).equals("TaskLocation")

def _generated_restore(env, targets):
    restore = action(targets.restore, "MSBuildGraphRestore")
    build = action(targets.build, "MSBuildGraph")
    debug = action(targets.debug, "MSBuildGraph")
    env.expect.that_collection(paths(restore.inputs)).contains("tests/analysis/App.csproj")
    env.expect.that_collection(paths(restore.inputs)).not_contains("tests/analysis/Source.cs")
    env.expect.that_collection(paths(build.inputs)).contains("tests/analysis/generated_restore.restore")
    env.expect.that_collection(paths(debug.inputs)).not_contains("tests/analysis/debug_restore.restore")

def _options(env, targets):
    for target, mnemonic in [(targets.public, "MSBuildGraph"), (targets.build, "MSBuildGraph"), (targets.restore, "MSBuildGraphRestore")]:
        step = action(target, mnemonic)
        env.expect.that_str(step.env["TARGET"]).equals("value")
        env.expect.that_str(step.env["OVERRIDE"]).equals("last=one,two")
        env.expect.that_str(step.env["BLANK"]).equals("")
        args = request(target, ".graph-request.json")["args"] if step.argv[-1].endswith(".graph-request.json") else json.decode(step.env["RULES_MSBUILD_GRAPH_ARGS"])
        env.expect.that_str(json.encode(args)).equals(json.encode(["-p:TargetArg=a b", "-p:Flag=one", "-p:Flag=two"]))

def _node_policy(env, targets, restricted):
    build = action(targets.prepared, "MSBuildGraph")
    restore = action(targets.restore, "MSBuildGraphRestore")
    env.expect.that_collection(paths(build.inputs)).contains("tests/analysis/safe_restore.restore")
    for step in [restore, build]:
        env.expect.that_str(step.env["RULES_MSBUILD_GRAPH_TRUSTED_SDK"]).equals("1")
        env.expect.that_bool("RULES_MSBUILD_PARTITION_RESTORE" in step.env).equals(False)
    for target, mnemonic in [(targets.graph, "MSBuildGraph"), (targets.restore, "MSBuildGraphRestore"), (targets.prepared, "MSBuildGraph")]:
        step = action(target, mnemonic)
        if step.argv[-1].endswith(".graph-request.json"):
            env.expect.that_bool(request(target, ".graph-request.json")["singleNode"]).equals(restricted)
        else:
            env.expect.that_str(step.env.get("RULES_MSBUILD_GRAPH_SINGLE_NODE", "")).equals("1" if restricted else "")

def graph_tests(name):
    """Declare graph analysis controls.

    Args:
        name: Test prefix.
    """

    sdk_tests(name)

    common = {"runner": ":runner_payload", "contract": "contract.json", "srcs": ["App.csproj", "Source.cs"], "tags": ["manual"]}
    msbuild_layout(name = "tool_layout", paths = {"Runner.dll": "Tasks.dll"}, tags = ["manual"])
    msbuild_tool(name = "task_tool", layout = ":tool_layout", entry_point = "Tasks.dll", property_name = "TaskLocation", tags = ["manual"])
    msbuild_nuget_package(name = "package", package_id = "Fixture", version = "1.0.0", archive = "fixture.nupkg", archive_sha256 = "0" * 64, content_hash = "eA==", tags = ["manual"])
    msbuild_package_lock(name = "package_lock", packages = [":package"], tags = ["manual"])
    msbuild_graph_output(name = "tree", graph = ":prepared", path = "bin", directory = True, tags = ["manual"])
    msbuild_graph(name = "graph", input_paths = {":tree": "prepared"}, package_lock = ":package_lock", bindings = [":task_tool"], project_outputs = {"App.csproj|net10.0": ["bin/Release/net10.0", "App.dll", "Exe"]}, **common)
    msbuild_graph_generated(name = "prepared", restore = ":safe_restore", **common)
    analysis_test(name = name + "_inputs", targets = {"graph": ":graph", "tool": ":task_tool", "layout": ":tool_layout", "package": ":package"}, impl = _inputs)

    layouts_tests(name, common)
    partitions_tests(name, common)
    publication_tests(name)
    coverage_tests(name)

    for case, attrs, message in [
        ("source_root", {"source_root": "other"}, "Graph source is outside source_root"),
        ("input_escape", {"input_paths": {"payload.txt": "../outside"}}, "Graph input_paths requires safe"),
    ]:
        msbuild_graph(name = case, **dict(common, **attrs))
        failure_test(name + "_" + case, ":" + case, message)
    graph_restore_rule(name = "safe_restore", **common)
    prepared = struct(sources = ["App.csproj"], input_paths = {})
    msbuild_graph_generated(name = "generated", prepared_restore = prepared, **common)
    msbuild_graph_generated(name = "debug", prepared_restore = prepared, debug_source_root = "/workspace", **common)
    analysis_test(
        name = name + "_generated_restore",
        targets = {"build": ":generated", "restore": ":generated_restore", "debug": ":debug"},
        impl = _generated_restore,
    )
    options = dict(
        common,
        env = select({"//conditions:default": {"TARGET": "value", "OVERRIDE": "initial"}}),
        args = select({"//conditions:default": ["-p:TargetArg=a b"]}),
    )
    msbuild_graph(name = "options", **options)
    msbuild_graph_generated(name = "options_generated", prepared_restore = prepared, **options)
    analysis_test(
        name = name + "_options",
        targets = {"public": ":options", "build": ":options_generated", "restore": ":options_generated_restore"},
        config_settings = {
            str(Label("//msbuild:env")): ["BLANK=", "OVERRIDE=first", "OVERRIDE=last=one,two"],
            str(Label("//msbuild:args")): ["-p:Flag=one", "-p:Flag=two"],
        },
        impl = _options,
    )
    for key in ["Home", "PATH", "DOTNET_ROOT", "RULES_MSBUILD_GRAPH_ARGS", "NuGet_Packages", "RestoreSources", "MSBuildSDKsPath", "pathMap", "Deterministic", "tz"]:
        case = "reserved_env_" + key.lower()
        msbuild_graph(name = case, env = {key: "invalid"}, **common)
        failure_test(name + "_" + case, ":" + case, "Reserved graph environment name: " + key)
    native.platform(name = "restricted_exec", parents = ["@platforms//host"], constraint_values = ["//msbuild:restricted_ipc"])
    node_targets = {"graph": ":graph", "restore": ":safe_restore", "prepared": ":prepared"}
    analysis_test(
        name = name + "_restricted_exec",
        targets = node_targets,
        config_settings = {"//command_line_option:extra_execution_platforms": [str(Label(":restricted_exec"))]},
        impl = lambda env, targets: _node_policy(env, targets, True),
    )
    analysis_test(
        name = name + "_restricted_target",
        targets = node_targets,
        config_settings = {
            "//command_line_option:platforms": str(Label(":restricted_exec")),
            "//command_line_option:extra_execution_platforms": ["@platforms//host"],
            "//command_line_option:action_env": [],
        },
        impl = lambda env, targets: _node_policy(env, targets, False),
    )
    analysis_test(
        name = name + "_single_node_ignores_action_env",
        targets = node_targets,
        config_settings = {"//command_line_option:action_env": ["RULES_MSBUILD_GRAPH_SINGLE_NODE=1"]},
        impl = lambda env, targets: _node_policy(env, targets, False),
    )
    analysis_test(
        name = name + "_single_node_flag",
        targets = node_targets,
        config_settings = {str(Label("//msbuild:single_node")): True},
        impl = lambda env, targets: _node_policy(env, targets, True),
    )
    msbuild_graph_output(name = "restore_tree", graph = ":safe_restore", path = "obj", directory = True, tags = ["manual"])
    msbuild_tool(name = "unsafe_tool", layout = ":tool_layout", entry_point = "../Tasks.dll", property_name = "TaskLocation", tags = ["manual"])
    failure_test(name + "_tool_escape", ":unsafe_tool", "Tool entry_point must be a safe")
