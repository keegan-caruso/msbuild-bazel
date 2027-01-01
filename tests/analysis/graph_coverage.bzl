"""Coverage metadata stays shared until the requesting test launcher."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildGraphInfo", "msbuild_graph_test")

# Exercise the precedence helper with real File identities and an overlapping DAG.
# buildifier: disable=bzl-visibility
load("//msbuild/private:coverage.bzl", "merge_coverage_sources")
load("//msbuild/testing:defs.bzl", "msbuild_graph")
load(":helpers.bzl", "FAKE_SDK_PLATFORM", "VSTEST_PATH", "VSTEST_RUNNER", "request", "runfile_paths")

def _coverage_view_impl(ctx):
    base = ctx.attr.graph[MSBuildGraphInfo]
    children = [base.coverage_sources] + [dep[MSBuildGraphInfo].coverage_sources for dep in ctx.attr.deps]
    local = {ctx.attr.path: ctx.file.source} if ctx.file.source else {}
    return [
        DefaultInfo(files = ctx.attr.graph[DefaultInfo].files),
        MSBuildGraphInfo(
            target = base.target,
            directory = base.directory,
            boundary = base.boundary,
            artifacts = base.artifacts,
            intermediates = base.intermediates,
            contract = base.contract,
            dotnet = base.dotnet,
            sdk = base.sdk,
            sdk_identity = base.sdk_identity,
            projects = base.projects,
            coverage_sources = merge_coverage_sources(local, children),
        ),
        coverage_common.instrumented_files_info(ctx, source_attributes = ["source"], dependency_attributes = ["graph", "deps"], extensions = ["cs"]),
    ]

_coverage_view = rule(
    implementation = _coverage_view_impl,
    attrs = {
        "graph": attr.label(providers = [MSBuildGraphInfo]),
        "deps": attr.label_list(providers = [MSBuildGraphInfo]),
        "source": attr.label(allow_single_file = [".cs"]),
        "path": attr.string(default = "shared.cs"),
    },
)

def _sources(env, target, expected):
    data = request(target, ".launch.json")
    env.expect.that_dict(data["testOptions"]["coverageSources"]).contains_exactly(expected)

def _collector(env, target, enabled):
    options = request(target, ".launch.json")["testOptions"]
    package = "tests/analysis/package.package"
    env.expect.that_bool(package in runfile_paths(target)).equals(enabled)
    env.expect.that_str(options["runner"]).equals(VSTEST_PATH)
    env.expect.that_str(options["coverage"]).equals("coverlet" if enabled else "")
    env.expect.that_bool(bool(options["coverageSources"])).equals(enabled)
    expected = "_main/" + package + "/Runner.dll" if enabled else None
    env.expect.that_bool(options["coverageCollector"] == expected).equals(True)

def _row_metadata(env, targets):
    for target in [targets.ordinary, targets.partitioned, targets.grouped, targets.whole, targets.diamond]:
        env.expect.that_str(type(target[MSBuildGraphInfo].coverage_sources)).equals("depset")
    rows = targets.diamond[MSBuildGraphInfo].coverage_sources.to_list()

    # The last branch repeats its ancestor. It must beat the first branch's
    # competing mapping, even though that ancestor is shared by both branches.
    shared = [file for path, file in rows if path == "shared.cs"]
    env.expect.that_str(shared[0].short_path).equals("tests/analysis/Source.cs")
    env.expect.that_str(shared[1].short_path).equals("tests/analysis/Library.cs")

def coverage_tests(name):
    """Register ordinary, partitioned, grouped and diamond coverage controls.

    Args:
      name: Shared analysis test prefix.
    """
    common = {"runner": ":runner_payload", "tags": ["manual"]}
    msbuild_graph(name = "coverage_group", contract = ":source_root_contract", external_projects = [":source_leaf"], split_outputs = True, output_layouts = ["App/App.csproj"], **common)
    msbuild_graph(name = "coverage_group_whole", contract = ":source_root_contract", project_outputs = {"App/App.csproj|net11.0": ["App/bin/Release/net11.0", "App.dll", "Exe"]}, **common)
    _coverage_view(name = "coverage_diamond_leaf", graph = ":graph", source = "Source.cs", tags = ["manual"])
    _coverage_view(name = "coverage_diamond_first", graph = ":coverage_diamond_leaf", source = "Library.cs", tags = ["manual"])
    _coverage_view(name = "coverage_diamond_last", graph = ":coverage_diamond_leaf", tags = ["manual"])
    for case, deps, source in [
        ("ancestor", [":coverage_diamond_first", ":coverage_diamond_last"], None),
        ("branch", [":coverage_diamond_last", ":coverage_diamond_first"], None),
        ("local", [":coverage_diamond_first", ":coverage_diamond_last"], "Group shared's file.cs"),
    ]:
        _coverage_view(name = "coverage_diamond_" + case, graph = ":graph", deps = deps, source = source, tags = ["manual"])
    msbuild_graph(
        name = "coverage_remapped",
        contract = "contract.json",
        srcs = ["App.csproj", "Source.cs"],
        source_root = "tests/analysis",
        input_paths = {"Library.cs": "Source.cs"},
        project_outputs = {"App.csproj|net11.0": ["app", "App.dll", "Exe"]},
        **common,
    )
    msbuild_graph_test(
        name = "coverage_collector",
        graph = ":graph",
        project = "App.csproj",
        test_protocol = "vstest",
        test_runner = VSTEST_RUNNER,
        test_coverage = "coverlet",
        test_coverage_collector = {":package": "Runner.dll"},
        tags = ["manual"],
    )
    for enabled in [False, True]:
        analysis_test(
            name = name + "_collector_" + ("enabled" if enabled else "disabled"),
            target = ":coverage_collector",
            impl = lambda env, target, enabled = enabled: _collector(env, target, enabled),
            config_settings = FAKE_SDK_PLATFORM | {"//command_line_option:collect_code_coverage": enabled},
        )
    ordinary = {"tests/analysis/Source.cs": "tests/analysis/Source.cs"}
    grouped = {"tests/analysis/" + path: "tests/analysis/" + path for path in ["Source.cs", "Library.cs", "Group shared's file.cs"]}
    for case, graph, project, expected, enabled in [
        ("ordinary", ":graph", "App.csproj", ordinary, True),
        ("remapped", ":coverage_remapped", "App.csproj", {"Source.cs": "tests/analysis/Library.cs"}, True),
        ("partitioned", ":starlark_part", "App.csproj", ordinary | {"tests/analysis/Library.cs": "tests/analysis/Library.cs"}, True),
        ("grouped", ":coverage_group", "App/App.csproj", grouped, True),
        ("whole_group", ":coverage_group_whole", "App/App.csproj", grouped, True),
        ("disabled", ":coverage_group", "App/App.csproj", {}, False),
        ("ancestor", ":coverage_diamond_ancestor", "App.csproj", ordinary | {"shared.cs": "tests/analysis/Source.cs"}, True),
        ("branch", ":coverage_diamond_branch", "App.csproj", ordinary | {"shared.cs": "tests/analysis/Library.cs"}, True),
        ("local", ":coverage_diamond_local", "App.csproj", ordinary | {"shared.cs": "tests/analysis/Group shared's file.cs"}, True),
    ]:
        target = "coverage_rows_" + case
        msbuild_graph_test(name = target, graph = graph, project = project, test_protocol = "mtp", test_coverage = "coverlet", tags = ["manual"])
        analysis_test(
            name = name + "_coverage_rows_" + case,
            target = ":" + target,
            impl = lambda env, target, expected = expected: _sources(env, target, expected),
            config_settings = FAKE_SDK_PLATFORM | {"//command_line_option:collect_code_coverage": enabled},
        )
    analysis_test(
        name = name + "_coverage_row_metadata",
        targets = {"ordinary": ":graph", "partitioned": ":starlark_part", "grouped": ":coverage_group", "whole": ":coverage_group_whole", "diamond": ":coverage_diamond_ancestor"},
        impl = _row_metadata,
    )
