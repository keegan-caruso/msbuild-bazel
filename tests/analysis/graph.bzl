"""Shared graph fixtures, inputs and execution policy."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildLayoutInfo", "MSBuildToolInfo", "msbuild_file_binding", "msbuild_graph", "msbuild_graph_output", "msbuild_graph_restore", "msbuild_layout", "msbuild_nuget_package", "msbuild_package_lock", "msbuild_tool")
load("//msbuild/testing:defs.bzl", "SyncProfileSettingInfo")
load(":graph_coverage.bzl", "coverage_tests")
load(":graph_layouts.bzl", "layouts_tests")
load(":graph_partitions.bzl", "partitions_tests")
load(":graph_publication.bzl", "publication_tests")
load(":graph_sdk.bzl", "sdk_tests")
load(":helpers.bzl", "action", "failure_test", "paths")

def _inputs(env, targets):
    build = action(targets.graph, "MSBuildGraph")
    env.expect.that_collection(paths(targets.graph[OutputGroupInfo].runner)).contains_exactly(["tests/analysis/Runner.dll"])
    env.expect.that_collection(paths(build.inputs)).contains_at_least(["tests/analysis/App.csproj", "tests/analysis/Source.cs", "tests/analysis/contract.json", "tests/analysis/sdk.txt"])
    env.expect.that_collection(build.argv).contains("0")

    # Archives are staged by Restore; the validation action must remain required
    # without exposing its expanded package tree as a graph input.
    env.expect.that_collection(paths(build.inputs)).contains_at_least(["tests/analysis/fixture.nupkg", "tests/analysis/package.validated.json"])
    env.expect.that_collection(paths(build.inputs)).not_contains("tests/analysis/package.package")
    env.expect.that_collection(paths(build.inputs)).contains("tests/analysis/tree/bin")
    env.expect.that_str(targets.tool[MSBuildToolInfo].entry_point).equals("Tasks.dll")
    env.expect.that_str(targets.tool[MSBuildToolInfo].directory.short_path).equals(targets.layout[MSBuildLayoutInfo].directory.short_path)

def _node_policy(env, targets, restricted):
    stable = action(targets.stable, "MSBuildGraph")
    env.expect.that_collection(paths(stable.inputs)).contains("msbuild/graph-sandbox.sh")
    env.expect.that_collection(paths(action(targets.graph, "MSBuildGraph").inputs)).not_contains("msbuild/graph-sandbox.sh")
    env.expect.that_bool(any([arg.startswith("--flagfile=") for arg in stable.argv])).equals(False)
    for target, mnemonic in [(targets.graph, "MSBuildGraph"), (targets.restore, "MSBuildGraphRestore"), (targets.stable, "MSBuildGraph")]:
        setting = action(target, mnemonic).env.get("RULES_MSBUILD_GRAPH_SINGLE_NODE", "")
        env.expect.that_str(setting).equals("1" if restricted else "")

def _sync_profile(env, target):
    env.expect.that_bool(target[SyncProfileSettingInfo].enabled).equals(True)

def _graph_profile(env, target):
    root = "tests/analysis/stable.graph/"
    env.expect.that_collection(paths(target[OutputGroupInfo].diagnostics)).contains_exactly([root + "report.json", root + "report.binlog"])
    env.expect.that_collection(paths(action(target, "MSBuildGraph").outputs)).contains(root + "report.binlog")

def graph_tests(name):
    """Declare graph analysis controls.

    Args:
        name: Test prefix.
    """

    sdk_tests(name)

    common = {"runner": ":runner_payload", "contract": "contract.json", "srcs": ["App.csproj", "Source.cs"], "tags": ["manual"]}
    msbuild_layout(name = "tool_layout", paths = {"Runner.dll": "Tasks.dll"}, tags = ["manual"])
    msbuild_tool(name = "task_tool", layout = ":tool_layout", entry_point = "Tasks.dll", tags = ["manual"])
    msbuild_file_binding(name = "binding", tool = ":task_tool", property_name = "TaskLocation", tags = ["manual"])
    msbuild_nuget_package(name = "package", package_id = "Fixture", version = "1.0.0", archive = "fixture.nupkg", archive_sha256 = "0" * 64, content_hash = "eA==", tags = ["manual"])
    msbuild_package_lock(name = "package_lock", packages = [":package"], tags = ["manual"])
    msbuild_graph_output(name = "tree", graph = ":stable", path = "bin", directory = True, tags = ["manual"])
    msbuild_graph(name = "graph", input_paths = {":tree": "prepared"}, package_lock = ":package_lock", bindings = [":binding"], project_outputs = {"App.csproj|net10.0": ["bin/Release/net10.0", "App.dll", "Exe"]}, **common)
    msbuild_graph(name = "stable", linux_stable_paths = True, **common)
    analysis_test(name = name + "_inputs", targets = {"graph": ":graph", "tool": ":task_tool", "layout": ":tool_layout"}, impl = _inputs)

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
    msbuild_graph_restore(name = "safe_restore", linux_stable_paths = True, **common)
    native.platform(name = "restricted_exec", parents = ["@platforms//host"], constraint_values = ["//msbuild:restricted_ipc"])
    node_targets = {"graph": ":graph", "restore": ":safe_restore", "stable": ":stable"}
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
        name = name + "_single_node_override",
        targets = node_targets,
        config_settings = {"//command_line_option:action_env": ["RULES_MSBUILD_GRAPH_SINGLE_NODE=1"]},
        impl = lambda env, targets: _node_policy(env, targets, True),
    )
    analysis_test(
        name = name + "_single_node_flag",
        targets = node_targets,
        config_settings = {str(Label("//msbuild:single_node")): True},
        impl = lambda env, targets: _node_policy(env, targets, True),
    )
    analysis_test(
        name = name + "_sync_profile_flag",
        target = Label("//msbuild:sync_profile"),
        config_settings = {str(Label("//msbuild:sync_profile")): True},
        impl = _sync_profile,
    )
    analysis_test(
        name = name + "_profile_environment",
        target = ":stable",
        config_settings = {"//command_line_option:action_env": ["RULES_MSBUILD_GRAPH_PROFILE=1"]},
        impl = _graph_profile,
    )
    msbuild_graph_output(name = "restore_tree", graph = ":safe_restore", path = "obj", directory = True, tags = ["manual"])
    msbuild_graph_restore(name = "unsafe_restore", **common)
    failure_test(name + "_restore_paths", ":unsafe_restore", "Prepared Restore requires linux_stable_paths")
    msbuild_tool(name = "unsafe_tool", layout = ":tool_layout", entry_point = "../Tasks.dll", tags = ["manual"])
    failure_test(name + "_tool_escape", ":unsafe_tool", "Tool entry_point must be a safe")
