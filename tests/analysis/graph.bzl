"""Shared graph fixtures, inputs and execution policy."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildBindingInfo", "MSBuildLayoutInfo", "msbuild_graph_output", "msbuild_layout", "msbuild_nuget_package", "msbuild_package_lock", "msbuild_restore_output", "msbuild_tool")
load("//msbuild:graph.bzl", "graph_restore_rule", "msbuild_graph_generated")
load("//msbuild/testing:defs.bzl", "msbuild_graph")
load("//msbuild/testing:internal.bzl", "MSBuildGraphRestoreInfo")
load(":graph_coverage.bzl", "coverage_tests")
load(":graph_layouts.bzl", "layouts_tests")
load(":graph_partitions.bzl", "partitions_tests")
load(":graph_publication.bzl", "publication_tests")
load(":graph_sdk.bzl", "sdk_tests")
load(":helpers.bzl", "action", "assert_env", "assert_inputs", "failure_cases", "failure_test", "paths", "platform_config", "request")

def _missing_restore_impl(_ctx):
    return [MSBuildGraphRestoreInfo(restore_mode = "prepared", directory = None)]

_missing_restore = rule(implementation = _missing_restore_impl)

def _inputs(env, targets):
    runtime = ["tests/analysis/" + path for path in ["dotnet", "host/fxr/mock", "shared/Microsoft.NETCore.App/mock", "Runner.dll"]]
    for target, mnemonic in [(targets.package, "MSBuildNugetExtract"), (targets.layout, "MSBuildLayout")]:
        step = assert_inputs(env, target, runtime, ["tests/analysis/sdk.txt", "tests/analysis/shared/Microsoft.AspNetCore.App/mock"], mnemonic)
        env.expect.that_str(step.argv[1]).contains("Runner.dll")
        assert_env(env, step, {"LANG": "C.UTF-8", "TZ": "UTC"})

    # Keep the archive and validation action without staging the expanded package.
    required = ["App.csproj", "Source.cs", "contract.json", "sdk.txt", "fixture.nupkg", "package.validated.json", "tree/bin"]
    build = assert_inputs(env, targets.graph, ["tests/analysis/" + path for path in required], ["tests/analysis/package.package"])
    env.expect.that_collection([file.basename for file in build.inputs.to_list()]).not_contains("SourceTools.dll")
    env.expect.that_collection(paths(targets.graph[OutputGroupInfo].runner)).contains_exactly(["tests/analysis/Runner.dll"])
    env.expect.that_str(build.argv[1]).contains("Runner.dll")
    env.expect.that_bool(request(targets.graph, ".graph-request.json")["retain"]).equals(False)
    env.expect.that_str(targets.tool[MSBuildBindingInfo].tool.entry_point).equals("Tasks.dll")
    env.expect.that_str(targets.tool[MSBuildBindingInfo].tool.directory.short_path).equals(targets.layout[MSBuildLayoutInfo].directory.short_path)
    env.expect.that_str(targets.tool[MSBuildBindingInfo].property_name).equals("TaskLocation")

def _restore_tree(env, target):
    data = request(target, ".output.json")
    env.expect.that_bool(data["restore"]).equals(True)
    env.expect.that_str(data["target"]).equals("Restore")
    env.expect.that_bool(data["directory"]).equals(True)
    env.expect.that_bool(data["workspace"].endswith("safe_restore.restore/prepared")).equals(True)
    assert_inputs(env, target, ["tests/analysis/safe_restore.restore"], mnemonic = "MSBuildGraphOutput")

def _generated_restore(env, targets):
    assert_inputs(env, targets.restore, ["tests/analysis/App.csproj"], ["tests/analysis/Source.cs"], "MSBuildGraphRestore")
    assert_inputs(env, targets.build, ["tests/analysis/generated_restore.restore"])
    assert_inputs(env, targets.debug, exclude = ["tests/analysis/debug_restore.restore"])

def _options(env, targets):
    for target, mnemonic in [(targets.public, "MSBuildGraph"), (targets.build, "MSBuildGraph"), (targets.restore, "MSBuildGraphRestore")]:
        step = action(target, mnemonic)
        assert_env(env, step, {"TARGET": "value", "OVERRIDE": "last=one,two", "BLANK": ""})
        args = request(target, ".graph-request.json")["args"]
        env.expect.that_str(json.encode(args)).equals(json.encode(["-p:TargetArg=a b", "-p:Flag=one", "-p:Flag=two"]))

def _node_policy(env, targets, restricted):
    build = assert_inputs(env, targets.prepared, ["tests/analysis/safe_restore.restore"])
    restore = action(targets.restore, "MSBuildGraphRestore")
    for step in [restore, build]:
        assert_env(env, step, {"RULES_MSBUILD_GRAPH_TRUSTED_SDK": "1"}, absent = ["RULES_MSBUILD_PARTITION_RESTORE"])
    for target in [targets.graph, targets.restore, targets.prepared]:
        env.expect.that_bool(request(target, ".graph-request.json")["singleNode"]).equals(restricted)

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
    msbuild_nuget_package(name = "vstest_cli", package_id = "Microsoft.TestPlatform.CLI", version = "18.13.0", archive = "fixture.nupkg", archive_sha256 = "0" * 64, content_hash = "eA==", tags = ["manual"])
    msbuild_package_lock(name = "package_lock", packages = [":package"], tags = ["manual"])
    msbuild_graph_output(name = "tree", graph = ":prepared", path = "bin", directory = True, tags = ["manual"])
    msbuild_graph(name = "graph", input_paths = {":tree": "prepared"}, package_lock = ":package_lock", bindings = [":task_tool"], project_outputs = {"App.csproj|net10.0": ["bin/Release/net10.0", "App.dll", "Exe"]}, **common)
    msbuild_graph_generated(name = "prepared", restore = ":safe_restore", **common)
    analysis_test(name = name + "_inputs", targets = {"graph": ":graph", "tool": ":task_tool", "layout": ":tool_layout", "package": ":package"}, impl = _inputs)

    layouts_tests(name, common)
    partitions_tests(name, common)
    publication_tests(name)
    coverage_tests(name)

    failure_cases(name, msbuild_graph, common, [
        ("source_root", {"source_root": "other"}, "Graph source is outside source_root"),
        ("input_escape", {"input_paths": {"payload.txt": "../outside"}}, "Graph input_paths requires safe"),
    ])
    graph_restore_rule(name = "safe_restore", **common)
    msbuild_graph(name = "implicit_whole", **common)
    msbuild_graph_generated(name = "invalid_inline", restore = ":implicit_whole_restore", **common)
    failure_test(name + "_explicit_inline", ":invalid_inline", "An explicit restore label requires a prepared Restore producer")
    _missing_restore(name = "missing_restore_tree", tags = ["manual"])
    msbuild_graph_generated(name = "invalid_prepared", restore = ":missing_restore_tree", **common)
    failure_test(name + "_missing_restore_tree", ":invalid_prepared", "prepared requires a Restore action with declared outputs")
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
    restricted_target = platform_config(":restricted_exec") | {
        "//command_line_option:extra_execution_platforms": ["@platforms//host"],
        "//command_line_option:action_env": [],
    }
    for case, settings, single in [
        ("restricted_exec", platform_config(execution = ":restricted_exec"), True),
        ("restricted_target", restricted_target, False),
        ("single_node_ignores_action_env", {"//command_line_option:action_env": ["RULES_MSBUILD_GRAPH_SINGLE_NODE=1"]}, False),
        ("single_node_flag", {str(Label("//msbuild:single_node")): True}, True),
    ]:
        analysis_test(name = name + "_" + case, targets = node_targets, config_settings = settings, impl = lambda env, targets, value = single: _node_policy(env, targets, value))
    msbuild_restore_output(name = "restore_tree", graph = ":safe_restore", path = "obj", directory = True, tags = ["manual"])
    analysis_test(name = name + "_restore_tree", target = ":restore_tree", impl = _restore_tree)
    msbuild_restore_output(name = "unsafe_restore_export", graph = ":safe_restore", path = "../outside", tags = ["manual"])
    failure_test(name + "_restore_escape", ":unsafe_restore_export", "Graph output requires a safe")
    msbuild_graph_output(name = "wrong_restore_export", graph = ":safe_restore", path = "obj", tags = ["manual"])
    failure_test(name + "_restore_provider", ":wrong_restore_export", "MSBuildGraphInfo")
    msbuild_restore_output(name = "wrong_graph_export", graph = ":graph", path = "bin", tags = ["manual"])
    failure_test(name + "_graph_provider", ":wrong_graph_export", "MSBuildGraphRestoreInfo")
    msbuild_tool(name = "unsafe_tool", layout = ":tool_layout", entry_point = "../Tasks.dll", property_name = "TaskLocation", tags = ["manual"])
    failure_test(name + "_tool_escape", ":unsafe_tool", "Tool entry_point must be a safe")
