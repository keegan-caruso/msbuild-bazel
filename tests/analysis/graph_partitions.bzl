"""Restore, partitioning and external references."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:truth.bzl", "matching")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild:defs.bzl", "MSBuildGraphInfo", "msbuild_graph_binary", "msbuild_graph_layout", "msbuild_graph_output", "msbuild_graph_test")
load("//msbuild:graph.bzl", "msbuild_graph_generated", "msbuild_graph_runner")
load("//msbuild:toolchain.bzl", "msbuild_toolchain")
load("//msbuild/testing:defs.bzl", "msbuild_graph", "sdk_fixture")
load(":helpers.bzl", "FAKE_SDK_PLATFORM", "action", "action_names", "assert_env", "assert_inputs", "failure_test", "paths", "platform_config", "request")

def _sandbox_inputs_flag(env, target, expected_direct):
    build = action(target)
    assert_env(env, build, {"TZ": "UTC", "LANG": "C.UTF-8", "Deterministic": "true"})
    env.expect.that_bool("sandbox-action" in build.argv).equals(expected_direct)

def _sandbox_generated_input(env, targets):
    source = "tests/analysis/Produced.cs"
    prefix = "tests/analysis/mapped_partition_restore.restore/src/"
    build = assert_inputs(env, targets.app, [source, prefix + "App/obj"])
    env.expect.that_collection(build.argv).contains("sandbox-action")
    env.expect.that_bool(build.argv[build.argv.index("src/App/Mapped.cs") - 1].endswith("/" + source)).equals(True)
    assert_inputs(env, targets.lib, [prefix + "Lib/obj"], [source, prefix + "App/obj"])
    assert_inputs(env, targets.restore, exclude = [source], mnemonic = "MSBuildGraphRestore")

def _xmldoc_mode(env, targets, expected):
    restore = action(targets.restore, "MSBuildGraphRestore")
    env.expect.that_str(restore.env.get("NUGET_XMLDOC_MODE", "")).equals(expected)

def _processor_budget(env, target, expected):
    build = assert_inputs(env, target, ["tests/analysis/cpu_graph__app.contract.json"], ["tests/analysis/contract.json"])
    env.expect.that_str(build.env.get("DOTNET_PROCESSOR_COUNT", "")).equals(expected)
    assert_env(env, build, {"RULES_MSBUILD_GRAPH_ARGS": json.encode(["-p:Sample=direct"])}, absent = ["UNRELATED_ACTION_SETTING"])

def _unified_cache_restore_package_free(env, targets):
    for target, mode in [(targets.restore, "create"), (targets.app, "apply")]:
        env.expect.that_str(request(target, ".graph-request.json")["partitionRestore"]).equals(mode)

def _windows_inline(env, targets):
    for target in [targets.restore, targets.shared, targets.generated]:
        env.expect.that_collection(action_names(target)).not_contains("MSBuildGraphRestore")
    for target in [targets.app, targets.lib, targets.plain, targets.whole]:
        build = request(target, ".graph-request.json")
        env.expect.that_bool(build["prepared"] == None and build["partitionRestore"] == None).equals(True)
    for target in [targets.app, targets.lib]:
        assert_inputs(env, target, ["tests/analysis/fixture.nupkg"])

def _independent_partition(env, targets):
    assert_inputs(env, targets.restore, ["tests/analysis/App.csproj", "tests/analysis/sdk.txt"], ["tests/analysis/Source.cs"], "MSBuildGraphRestore")
    assert_inputs(env, targets.app, ["tests/analysis/Source.cs", "tests/analysis/sdk.txt"])
    dll = "tests/analysis/independent__app.graph/files/app/App.dll"
    env.expect.that_collection(paths(targets.project[DefaultInfo].files)).contains_exactly([dll])
    env.expect.that_collection(paths(action(targets.file, "Symlink").inputs)).contains_exactly([dll])
    env.expect.that_collection(paths(action(targets.directory, "MSBuildGraphOutput").inputs)).contains(dll)

def _connected_shared_restore_globs(env, targets):
    shared = ["tests/analysis/" + file for file in ["App.csproj", "Library.csproj", "launcher-template.txt"]]
    assert_inputs(env, targets.restore, shared, ["tests/analysis/Source.cs"], "MSBuildGraphRestore")
    assert_inputs(env, targets.app, ["tests/analysis/Source.cs"])

def _locked_inputs(env, targets):
    prefix = "tests/analysis/locked_restore.restore/"
    assert_inputs(env, targets.restore, ["tests/analysis/fixture.nupkg"], ["tests/analysis/Source.cs"], "MSBuildGraphRestore")
    for target, expected in [(targets.app, ["app/obj", ".nuget/fixture/1.0.0"]), (targets.lib, ["lib/obj"])]:
        inputs = paths(action(target).inputs)
        env.expect.that_collection(inputs).not_contains("tests/analysis/fixture.nupkg")
        env.expect.that_collection([path.removeprefix(prefix) for path in inputs if path.startswith(prefix)]).contains_exactly(expected)

def _external_projects(env, targets):
    base = "tests/analysis/"
    root = base + "producer.graph/files/"
    reference = root + "obj/ref/Library.dll"
    runtime = [root + "lib/Library.dll", root + "lib/Library.pdb"]
    sources = [base + path for path in ["consumer.contract.json", "Library.csproj", "App.csproj", "Source.cs"]]
    assert_inputs(env, targets.consumer, [reference] + sources, runtime + [base + "Library.cs"])
    assert_inputs(env, targets.layout, runtime + [base + "consumer.graph/copies/app.json"], [reference], "MSBuildGraphLayout")
    assert_inputs(env, targets.producer, exclude = [base + "Source.cs"])
    assert_inputs(env, targets.fallback, [base + "impl_producer.graph/files/lib/Library.dll"])

def _partitions(env, targets):
    prefix = "tests/analysis/grouped__"
    env.expect.that_bool(request(targets.app, ".graph-request.json")["singleNode"]).equals(True)
    lib = prefix + "lib.graph/files/obj/ref/Library.dll"
    impl = prefix + "lib.graph/files/lib/Library.dll"
    app = prefix + "app.graph/files/app/App.dll"
    graph = targets.graph
    env.expect.that_collection(paths(graph[DefaultInfo].files)).contains_exactly(paths(targets.app[DefaultInfo].files) + paths(targets.lib[DefaultInfo].files))
    env.expect.that_collection(paths(graph[OutputGroupInfo].diagnostics)).contains_exactly([prefix + group + ".graph/report.json" for group in ["app", "lib"]])
    env.expect.that_collection(paths(graph[OutputGroupInfo].runner)).contains_exactly(["tests/analysis/Runner.dll"])
    env.expect.that_collection(paths(targets.reference[DefaultInfo].files)).contains_exactly([lib])
    assert_inputs(env, targets.app, [lib], [impl])
    assert_inputs(env, targets.lib, exclude = ["tests/analysis/Source.cs"])
    assert_inputs(env, targets.launch, [impl, app], [lib, "tests/analysis/grouped.graph/workspace"], "MSBuildGraphRuntime")
    assert_inputs(env, targets.metadata, ["tests/analysis/grouped.graph/workspace"], [prefix + "app.graph/extras/app"], "MSBuildGraphOutput")
    assert_inputs(env, graph, [impl, lib, app, prefix + "app.graph/other", prefix + "lib.graph/other"], mnemonic = "MSBuildGraphWorkspace")
    for part in [targets.app, targets.lib]:
        env.expect.that_collection(action_names(part)).not_contains("MSBuildGraphWorkspace")

def _project_edges(env, targets):
    # Both branches need Leaf. Spare shares their partition but is unrelated.
    contract_action = action(targets.contracts, "MSBuildGraphContract")
    env.expect.that_collection(contract_action.argv).contains("select")
    env.expect.that_bool(any(["GraphBuild.dll" in arg for arg in contract_action.argv])).equals(False)
    plans = request(targets.contracts, ".selection.json")
    selection = [plan for output, plan in plans.items() if output.endswith("/diamond__app.contract.json")][0]
    env.expect.that_collection(selection["Projects"]).contains_exactly(["App.csproj", "Left.csproj", "Right.csproj", "Leaf.csproj"])
    env.expect.that_collection(selection["ExternalProjects"].keys()).contains_exactly(["Left.csproj", "Right.csproj", "Leaf.csproj"])
    assert_inputs(env, targets.app, exclude = ["tests/analysis/diamond__branches.graph/files/Spare/Spare.dll"])
    env.expect.that_collection(targets.root[TestingAspectInfo].actions).has_size(0)

def _deep_reference_inputs(env, targets):
    def external(contracts, graph):
        plans = request(contracts, ".selection.json")
        return [plan["ExternalProjects"] for output, plan in plans.items() if output.endswith("/" + graph + "__app.contract.json")][0]

    selected = external(targets.contracts, "deep")
    fallback = external(targets.fallback_contracts, "deep_no_ref")
    required, excluded = [], []
    for project in ["Outer", "Inner", "Leaf"]:
        root = "tests/analysis/deep__" + project.lower() + ".graph/"
        dll = project + ".dll"
        key = project + ".csproj"
        env.expect.that_bool(selected[key]["ReferenceOnly"]).equals(project != "Leaf")
        required.append(root + "files/" + project + "/ref/" + dll)
        excluded.append(root + "files/" + project + "/" + dll)
        if project != "Leaf":
            env.expect.that_bool(fallback[key]["ReferenceOnly"]).equals(False)
            required.append(root + "references/" + project + "/" + dll + ".json")
    assert_inputs(env, targets.app, required, excluded)

    app_plan = request(targets.app, ".publication.json")
    env.expect.that_collection(app_plan["Indirect"].keys()).contains_exactly(["Inner.csproj", "Leaf.csproj"])
    for target, project, dependency in [(targets.outer, "Outer", "Inner"), (targets.inner, "Inner", "Leaf")]:
        versions = request(target, ".publication.json")["Versions"]
        env.expect.that_collection(versions[project + "/" + project + ".dll"].keys()).contains_exactly([dependency + ".csproj"])

def _packaging_partitions(env, targets, target):
    env.expect.that_str(targets.lib[MSBuildGraphInfo].target).equals("Build")
    env.expect.that_str(targets.app[MSBuildGraphInfo].target).equals(target)
    _sandbox_inputs_flag(env, targets.lib, True)
    _sandbox_inputs_flag(env, targets.app, False)
    graph = targets.graph[MSBuildGraphInfo]
    env.expect.that_str(graph.target).equals(target)
    expected = ["App.csproj|net10.0"]
    if target == "Pack":
        expected.append("Library.csproj|net10.0")
    env.expect.that_collection(graph.projects.keys()).contains_exactly(expected)
    contract = request(targets.contracts, "__root.contract.json")
    env.expect.that_collection(contract["DefinitionDigests"].keys()).contains("Directory.Build.props")
    library = contract["Projects"]["Library.csproj"]["Configurations"][0]
    env.expect.that_collection(library.keys()).not_contains("PackOutputFiles")
    env.expect.that_collection(library.keys()).not_contains("PublishDirectory")
    env.expect.that_collection(library["Inputs"]).contains_exactly([
        "Library.csproj",
        ".graph-refs/lib/Library.dll",
        ".graph-refs/obj/ref/Library.dll",
        ".graph-refs/lib/Library.pdb",
    ])

def _automatic_partitions(env, targets):
    prefix = "tests/analysis/"
    root = prefix + "automatic__lib.graph/files/"
    assert_inputs(env, targets.app, [root + "obj/ref/Library.dll"], [root + "lib/Library.dll"])
    for target in [targets.default, targets.small, targets.retained, targets.unsupported]:
        env.expect.that_collection(paths(action(target).inputs)).contains(prefix + "Source.cs")
    env.expect.that_collection(paths(targets.small_ref[DefaultInfo].files)).contains_exactly([prefix + "small.graph/files/obj/ref/Library.dll"])

def _starlark_contracts(env, targets):
    env.expect.that_collection(action_names(targets.contracts)).not_contains("MSBuildGraphContract")
    env.expect.that_collection(action_names(targets.contracts)).contains("FileWrite")
    assert_inputs(env, targets.app, ["tests/analysis/starlark_part__app.contract.json"], ["tests/analysis/Library.cs"])
    assert_inputs(env, targets.lib, exclude = ["tests/analysis/Source.cs"])

    # Split MTP test bypasses MSBuildGraphRuntime and uses runtimeLayout + entryFile.
    env.expect.that_collection(action_names(targets.mtp)).not_contains("MSBuildGraphRuntime")
    launch = request(targets.mtp, ".launch.json")
    env.expect.that_bool(len(launch.get("runtimeLayout", [])) > 0).equals(True)
    env.expect.that_str(launch["runtimeHost"]["entryFile"]).contains("dotnet")

def _external_coverage(env, target):
    sources = ["Library.cs", "Source.cs"]
    env.expect.that_collection(paths(target[InstrumentedFilesInfo].instrumented_files)).contains_at_least(["tests/analysis/" + src for src in sources])
    coverage = request(target, ".launch.json")["testOptions"]["coverageSources"]
    for src in sources:
        env.expect.that_str(coverage[src]).equals("tests/analysis/" + src)

def _project_pair(app, lib):
    return dict(
        project_outputs = {app + "|net10.0": ["app", "App.dll", "Exe"], lib + "|net10.0": ["lib", "Library.dll", "Library"]},
        project_artifacts = {lib + "|net10.0": ["obj/ref/Library.dll", "lib/Library.pdb"]},
        project_references = {app: [lib], lib: []},
    )

def partitions_tests(name, common):
    """Register partition checks for the shared graph fixtures.

    Args:
        name: Test name prefix.
        common: Shared graph attributes.
    """

    boundary = dict(
        common,
        split_outputs = True,
        srcs = ["App.csproj", "Source.cs", "Library.csproj", "Library.cs"],
        source_root = "tests/analysis",
        project_inputs = {"App.csproj": ["App.csproj", "Source.cs"], "Library.csproj": ["Library.csproj", "Library.cs"]},
        project_definitions = ["App.csproj", "Library.csproj"],
        runtime_copies = {"app": ["lib/Library.dll", "lib/Library.pdb"]},
        **_project_pair("App.csproj", "Library.csproj"),
    )
    groups = {"app": ["App.csproj"], "lib": ["Library.csproj"]}
    msbuild_toolchain(name = "restore_windows_sdk", dotnet = "dotnet", runner = "Runner.dll", sdk = ":sdk_files_components", runtime_identifier = "win-x64", tags = ["manual"])
    native.toolchain(name = "restore_windows_toolchain", toolchain = ":restore_windows_sdk", toolchain_type = "//msbuild:toolchain_type", tags = ["manual"])
    windows = platform_config(":native_launcher_windows", toolchains = [":restore_windows_toolchain"])
    msbuild_graph(name = "forced_plain", cache_restore = True, **common)
    failure_test(name + "_plain_restore_posix", ":forced_plain_restore", "cache_restore requires a partition plan")
    analysis_test(
        name = name + "_plain_restore_windows",
        target = ":forced_plain_restore",
        config_settings = windows,
        expect_failure = True,
        impl = lambda env, subject: env.expect.that_target(subject).failures().contains_predicate(matching.contains("cache_restore requires ordinary POSIX partitions")),
    )
    sdk_fixture(name = "osx_sdk_files", dotnet = "dotnet", srcs = [":sdk_files", "templates/optional.txt"])
    msbuild_toolchain(name = "osx_sdk", dotnet = "dotnet", runner = "Runner.dll", sdk = ":osx_sdk_files_components", runtime_identifier = "osx-arm64", tags = ["manual"])
    native.toolchain(name = "osx_toolchain", toolchain = ":osx_sdk", toolchain_type = "//msbuild:toolchain_type", tags = ["manual"])
    msbuild_graph_runner(name = "osx_runner", tags = ["manual"])
    partitioned = dict(boundary, source_root = "", partitions = groups, split_outputs = False)
    cached = dict(partitioned, cache_restore = True)
    msbuild_graph_generated(name = "missing_sandbox_sdk", sandbox_inputs = True, **partitioned)
    failure_test(name + "_missing_sandbox_sdk", ":missing_sandbox_sdk__lib", "sandbox_inputs requires a graph runner providing RunnerSdkInfo")
    msbuild_graph_generated(name = "windows_locked", cache_restore = None, package_lock = ":package_lock", **partitioned)
    msbuild_graph_generated(name = "windows_plain", cache_restore = None, **partitioned)
    msbuild_graph_generated(name = "windows_forced", cache_restore = True, package_lock = ":package_lock", **partitioned)
    failure_test(name + "_windows_forced", ":windows_forced_restore", "cache_restore requires an ordinary POSIX Build", windows)
    analysis_test(
        name = name + "_windows_inline",
        targets = {
            "restore": ":windows_locked_restore",
            "app": ":windows_locked__app",
            "lib": ":windows_locked__lib",
            "shared": ":windows_plain_partition_restore",
            "plain": ":windows_plain__app",
            "generated": ":generated_restore",
            "whole": ":generated",
        },
        config_settings = windows,
        impl = _windows_inline,
    )
    msbuild_graph_generated(name = "auto_sandbox_graph", automatic_sandbox_inputs = True, **dict(cached, runner = ":osx_runner"))
    analysis_test(name = name + "_sandbox_inputs_default_staged", target = ":auto_sandbox_graph__app", impl = lambda env, target: _sandbox_inputs_flag(env, target, False))

    # A source file in the root package has no parent directory in the execroot.
    sdk_fixture(name = "root_sdk_files", dotnet = "//:LICENSE", srcs = ["//:LICENSE"])
    msbuild_toolchain(name = "root_sdk", dotnet = "//:LICENSE", runner = "Runner.dll", sdk = ":root_sdk_files_components", runtime_identifier = "linux-arm64", tags = ["manual"])
    native.toolchain(name = "root_toolchain", toolchain = ":root_sdk", toolchain_type = "//msbuild:toolchain_type", tags = ["manual"])
    analysis_test(
        name = name + "_sandbox_inputs_root_sdk",
        target = ":auto_sandbox_graph__app",
        config_settings = platform_config(toolchains = [":root_toolchain"]) | {str(Label("//msbuild:sandbox_inputs")): True},
        impl = lambda env, target: env.expect.that_str(action(target).argv[4]).equals("."),
    )
    for case, settings in [("flag", platform_config(toolchains = [":osx_toolchain"])), ("linux", {})]:
        for mode, enabled in [("enabled", True), ("disabled", False)]:
            analysis_test(
                name = name + "_sandbox_inputs_" + case + "_" + mode,
                target = ":auto_sandbox_graph__app",
                config_settings = settings | {str(Label("//msbuild:sandbox_inputs")): enabled},
                impl = lambda env, target, enabled = enabled: _sandbox_inputs_flag(env, target, enabled),
            )
    native.genrule(name = "produced_cs", outs = ["Produced.cs"], cmd = "touch $@", tags = ["manual"])
    app = "src/App/App.csproj"
    lib = "src/Lib/Library.csproj"
    mapped = dict(
        cached,
        runner = ":adapter_runner",
        sandbox_inputs = True,
        partitions = {"app": [app], "lib": [lib]},
        project_inputs = {app: [app, "src/App/Mapped.cs"], lib: [lib]},
        project_definitions = [app, lib],
        **_project_pair(app, lib),
    )
    msbuild_graph_generated(name = "mapped_shared", input_paths = {":produced_cs": "src/App/Mapped.cs"}, **mapped)
    failure_test(name + "_sandbox_shared_mapping", ":mapped_shared_partition_restore", "requires unique generated C# project inputs")
    mapped["restore_compile_inputs"] = ["src/App/Mapped.cs"]
    msbuild_graph_generated(name = "mapped", input_paths = {":produced_cs": "src/App/Mapped.cs"}, **mapped)
    analysis_test(
        name = name + "_sandbox_generated_input",
        targets = {"app": ":mapped__app", "lib": ":mapped__lib", "restore": ":mapped_partition_restore"},
        impl = _sandbox_generated_input,
    )
    msbuild_graph_generated(name = "mapped_source", input_paths = {"Source.cs": "src/App/Mapped.cs"}, **mapped)
    failure_test(name + "_sandbox_source_mapping", ":mapped_source__app", "requires unique generated C# project inputs")
    msbuild_graph_generated(name = "cpu_graph", args = ["-p:Sample=direct"], sandbox_inputs = True, **dict(partitioned, runner = ":adapter_runner"))
    for suffix, settings, expected in [
        ("", {"//command_line_option:action_env": ["DOTNET_PROCESSOR_COUNT=1", "UNRELATED_ACTION_SETTING=ignore"]}, ""),
        ("_flag", {str(Label("//msbuild:env")): ["DOTNET_PROCESSOR_COUNT=1"]}, "1"),
    ]:
        analysis_test(name = name + "_processor_budget" + suffix, target = ":cpu_graph__app", config_settings = settings, impl = lambda env, target, value = expected: _processor_budget(env, target, value))
    msbuild_graph_generated(name = "unified_restore_graph", **cached)
    analysis_test(name = name + "_unified_cache_restore_package_free", targets = {"restore": ":unified_restore_graph_partition_restore", "app": ":unified_restore_graph__app"}, impl = _unified_cache_restore_package_free)
    globs = dict(boundary, source_root = "", partitions = groups, cache_restore = True, project_inputs = {"App.csproj": ["App.csproj"], "Library.csproj": ["Library.csproj"]})
    msbuild_graph_generated(
        name = "independent",
        shared_srcs = [],
        project_compile_globs = {"App.csproj": ["Source*.cs"]},
        **dict(globs, project_references = {"App.csproj": [], "Library.csproj": []}, runtime_copies = {}),
    )
    part = {"graph": ":independent__app", "tags": ["manual"]}
    for suffix, attrs in [
        ("project", {"project": "App.csproj"}),
        ("file", {"path": "app/App.dll"}),
        ("directory", {"path": "app", "directory": True}),
        ("missing", {"path": "app/Other.dll"}),
    ]:
        msbuild_graph_output(name = "part_" + suffix, **(part | attrs))
    failure_test(name + "_missing_partition_file", ":part_missing", "no workspace")
    msbuild_graph_binary(name = "part_missing_binary", assembly = "app/Other.dll", **part)
    failure_test(name + "_missing_partition_binary", ":part_missing_binary", "no workspace")
    analysis_test(
        name = name + "_independent_partition",
        targets = {"restore": ":independent__app__restore", "app": ":independent__app", "project": ":part_project", "file": ":part_file", "directory": ":part_directory"},
        impl = _independent_partition,
    )
    msbuild_graph_generated(name = "connected_shared_globs", shared_srcs = ["launcher-template.txt"], project_compile_globs = {"App.csproj": ["Source*.cs", "launcher-template.txt"]}, **globs)
    analysis_test(name = name + "_connected_shared_restore_globs", targets = {"restore": ":connected_shared_globs_partition_restore", "app": ":connected_shared_globs__app"}, impl = _connected_shared_restore_globs)
    msbuild_graph_generated(name = "locked_restore_bindings", bindings = [":task_tool"], package_lock = ":package_lock", **cached)
    failure_test(name + "_locked_restore_bindings", ":locked_restore_bindings_restore", "cache_restore requires an ordinary POSIX Build with a synchronized package lock")
    msbuild_graph_generated(name = "grouped", partitions = groups, automatic_partitions = {"ignored": ["Missing.csproj"]}, **dict(boundary, split_outputs = False))
    app, lib = "app/App.csproj", "lib/Library.csproj"
    locked = dict(
        common | _project_pair(app, lib),
        cache_restore = True,
        package_lock = ":package_lock",
        partitions = {"app": [app], "lib": [lib]},
        project_inputs = {app: ["Source.cs"], lib: []},
        project_packages = {app: ["fixture/1.0.0"], lib: []},
        source_root = "tests/analysis",
        restore_compile_inputs = ["Source.cs"],
    )
    for case, projects in {
        "duplicate": ["app/App.csproj", "app/Other.csproj"],
        "nested": ["app/obj/generated/Other.csproj", "app/App.csproj"],
        "packages": [".nuget/pkg/1/App.csproj"],
    }.items():
        target = "overlap_" + case
        msbuild_graph_generated(
            name = target,
            **dict(locked, project_packages = {project: [] for project in projects}),
        )
        failure_test(name + "_" + target, ":" + target + "_restore", "Overlapping Restore outputs")

    msbuild_graph_generated(name = "locked", **locked)
    analysis_test(name = name + "_locked_inputs", targets = {"app": ":locked__app", "lib": ":locked__lib", "restore": ":locked_restore"}, impl = _locked_inputs)
    for case, setting, expected in [
        ("restore_environment", str(Label("//msbuild:env")), "skip"),
        ("xmldoc_ignores_action_env", "//command_line_option:action_env", ""),
    ]:
        analysis_test(name = name + "_" + case, targets = {"restore": ":locked_restore"}, config_settings = {setting: ["NUGET_XMLDOC_MODE=skip"]}, impl = lambda env, targets, value = expected: _xmldoc_mode(env, targets, value))
    projects = ["App", "Left", "Right", "Leaf", "Spare"]
    msbuild_graph_generated(
        name = "diamond",
        partitions = {"app": ["App.csproj"], "branches": ["Left.csproj", "Right.csproj", "Spare.csproj"], "leaf": ["Leaf.csproj"]},
        project_outputs = {p + ".csproj|net10.0": [p, p + ".dll", "Library"] for p in projects},
        project_artifacts = {p + ".csproj|net10.0": ["", ""] for p in projects},
        project_inputs = {p + ".csproj": [] for p in projects},
        project_references = {
            "App.csproj": ["Left.csproj", "Right.csproj"],
            "Left.csproj": ["Leaf.csproj"],
            "Right.csproj": ["Leaf.csproj"],
            "Leaf.csproj": [],
            "Spare.csproj": [],
        },
        **common,
    )
    analysis_test(name = name + "_project_edges", targets = {"app": ":diamond__app", "contracts": ":diamond__contracts", "root": ":diamond__projects/0"}, impl = _project_edges)
    deep_projects = ["App", "Outer", "Inner", "Leaf"]
    chain = [p + ".csproj" for p in deep_projects]
    deep_common = dict(
        common,
        partitions = {p.lower(): [p + ".csproj"] for p in deep_projects},
        project_outputs = {p + ".csproj|net10.0": [p, p + ".dll", "Exe" if p == "App" else "Library"] for p in deep_projects},
        project_inputs = {p: [] for p in chain},
        project_references = {p: chain[i + 1:i + 2] for i, p in enumerate(chain)},
        reference_inputs = True,
        resolve_external_dependencies = True,
    )
    for target, missing in [("deep", ["App"]), ("deep_no_ref", ["App", "Leaf"])]:
        artifacts = {p + ".csproj|net10.0": ["" if p in missing else p + "/ref/" + p + ".dll", ""] for p in deep_projects}
        msbuild_graph_generated(name = target, project_artifacts = artifacts, **deep_common)
    analysis_test(
        name = name + "_deep_reference_inputs",
        targets = {
            "app": ":deep__app",
            "outer": ":deep__outer",
            "inner": ":deep__inner",
            "contracts": ":deep__contracts",
            "fallback_contracts": ":deep_no_ref__contracts",
        },
        impl = _deep_reference_inputs,
    )
    auto = dict(boundary, partitions = "auto", split_outputs = False)
    planned = dict(auto, automatic_partitions = groups)
    for target, attrs in [
        ("automatic", planned),
        ("ordinary", dict(boundary, automatic_partitions = groups, split_outputs = False)),
        ("retained_auto", dict(planned, retain_intermediates = True)),
        ("unsupported_auto", dict(planned, project_references = {})),
        ("small", auto),
    ]:
        msbuild_graph_generated(name = target, **attrs)
    msbuild_graph_output(name = "small_ref", project = "Library.csproj", graph = ":small", artifact = "reference", tags = ["manual"])
    analysis_test(
        name = name + "_automatic_partitions",
        targets = {
            "app": ":automatic__app",
            "default": ":ordinary",
            "small": ":small",
            "small_ref": ":small_ref",
            "retained": ":retained_auto",
            "unsupported": ":unsupported_auto",
        },
        impl = _automatic_partitions,
    )

    msbuild_graph_output(name = "grouped_ref", project = "Library.csproj", graph = ":grouped", artifact = "reference", tags = ["manual"])
    msbuild_graph_output(name = "grouped_metadata", path = "app/App.deps.json", graph = ":grouped", tags = ["manual"])
    msbuild_graph_binary(name = "grouped_app", project = "App.csproj", graph = ":grouped", tags = ["manual"])
    analysis_test(name = name + "_partitions", targets = {"graph": ":grouped", "app": ":grouped__app", "lib": ":grouped__lib", "reference": ":grouped_ref", "metadata": ":grouped_metadata", "launch": ":grouped_app"}, impl = _partitions)
    starlark_contract = json.encode({
        "Version": 2,
        "Entry": "App.csproj",
        "Entries": ["App.csproj"],
        "SdkVersion": "11.0.101",
        "RestorePlan": "ProjectOnly",
        "RestoreLockedMode": [],
        "ExecutionEngine": "InProcess",
        "Properties": {"Configuration": "Release"},
        "SharedInputs": [],
        "DefinitionDigests": {"App.csproj": "0" * 64, "Library.csproj": "1" * 64},
        "Projects": {
            "App.csproj": {"Inputs": [], "OutputDirectories": [], "Configurations": [{"Properties": {"Configuration": "Release"}, "Inputs": ["App.csproj", "Source.cs"], "OutputDirectories": ["app"], "ReferenceBoundary": True}]},
            "Library.csproj": {"Inputs": [], "OutputDirectories": [], "Configurations": [{"Properties": {"Configuration": "Release"}, "Inputs": ["Library.csproj", "Library.cs"], "OutputDirectories": ["lib"], "ReferenceBoundary": True}]},
        },
        "PartitionReferences": {"App.csproj": ["Library.csproj"], "Library.csproj": []},
    })
    msbuild_graph_generated(name = "starlark_part", contract_json = starlark_contract, shared_srcs = [], managed_sdk = True, **partitioned)
    msbuild_graph_test(name = "split_mtp", graph = ":selected", project = "App.csproj", test_protocol = "mtp", tags = ["manual"])
    analysis_test(
        name = name + "_starlark_contracts_and_split_mtp",
        targets = {"contracts": ":starlark_part__contracts", "app": ":starlark_part__app", "lib": ":starlark_part__lib", "mtp": ":split_mtp"},
        impl = _starlark_contracts,
        config_settings = FAKE_SDK_PLATFORM,
    )
    msbuild_graph_generated(name = "missing_inline", target_roots = {"Build": ["App.csproj"]}, **planned)
    failure_test(name + "_missing_inline", ":missing_inline__contracts", "require contract_json")

    # A multi-target owner can have project-level definitions absent from
    # every configured inner build. Retain their digests in the projection.
    coordinated = json.decode(starlark_contract)
    coordinated.pop("PartitionReferences")
    coordinated["PackageDigests"] = ["sdk"]
    coordinated["DefinitionDigests"]["Directory.Build.props"] = "2" * 64
    app_project = coordinated["Projects"]["App.csproj"]
    app_project["Inputs"] = ["Directory.Build.props"]
    app_project["Configurations"].append({"Inputs": [], "OutputDirectories": []})
    coordinated["Projects"]["Library.csproj"]["Configurations"][0].update(
        PackOutputFiles = ["pkg/Library.nupkg"],
        PublishDirectory = "lib/publish",
    )

    # The library sorts first but receives only Build from the SDK. The
    # aggregate still represents the application target requested by the user.
    for target in ["Pack", "Publish"]:
        prefix = "dispatch_" + target.lower()
        msbuild_graph_generated(
            name = prefix,
            target = target,
            contract_json = json.encode(coordinated),
            target_roots = {target: ["App.csproj"]},
            publish_outputs = {"App.csproj|net10.0": ["app/publish", "App.dll", "Exe"]},
            automatic_partitions = {"dependency": ["Library.csproj"], "root": ["App.csproj"]},
            automatic_sandbox_inputs = True,
            **dict(auto, source_root = "", runner = ":osx_runner"),
        )
        analysis_test(
            name = name + "_" + prefix,
            config_settings = {str(Label("//msbuild:sandbox_inputs")): True},
            targets = {"contracts": ":" + prefix + "__contracts", "graph": ":" + prefix, "lib": ":" + prefix + "__dependency", "app": ":" + prefix + "__root"},
            impl = lambda env, targets, target = target: _packaging_partitions(env, targets, target),
        )
    msbuild_graph_generated(
        name = "nested_partitions",
        partitions = groups,
        **dict(boundary, project_outputs = {"App.csproj|net10.0": ["app", "App.dll", "Exe"], "Library.csproj|net10.0": ["app/sub", "Library.dll", "Library"]}, runtime_copies = {}),
    )
    failure_test(name + "_nested_partitions", ":nested_partitions", "Nested project output directories")
    for prefix, attributes in [("", boundary), ("impl_", dict(boundary, project_artifacts = {"Library.csproj|net10.0": ["", "lib/Library.pdb"]}))]:
        msbuild_graph_generated(name = prefix + "producer", entry_projects = ["Library.csproj"], **attributes)
        msbuild_graph_generated(name = prefix + "consumer", entry_projects = ["App.csproj"], external_projects = [":" + prefix + "producer"], **attributes)
    msbuild_graph_layout(name = "external_layout", project = "App.csproj", graph = ":consumer", tags = ["manual"])
    msbuild_graph_test(name = "external_coverage_test", graph = ":consumer", project = "App.csproj", test_protocol = "mtp", test_coverage = "coverlet", tags = ["manual"])
    analysis_test(name = name + "_external_coverage", target = ":external_coverage_test", impl = _external_coverage, config_settings = FAKE_SDK_PLATFORM | {"//command_line_option:collect_code_coverage": True})
    analysis_test(name = name + "_external", targets = {"producer": ":producer", "consumer": ":consumer", "layout": ":external_layout", "fallback": ":impl_consumer"}, impl = _external_projects)
    for case, entries, dependencies, message in [
        ("unknown_entry", ["Unknown.csproj"], [], "Unknown synchronized project"),
        ("external_entry", ["Library.csproj"], [":producer"], "Cannot use an external project as an entry"),
        ("no_selection", [], [":producer"], "External projects require entry_projects"),
        ("ambiguous_producer", ["App.csproj"], [":producer", ":impl_producer"], "Multiple producers"),
        ("invalid_external", ["App.csproj"], [":selected"], "same synchronized contract"),
    ]:
        msbuild_graph_generated(name = case, entry_projects = entries, external_projects = dependencies, **boundary)
        failure_test(name + "_" + case, ":" + case, message)
