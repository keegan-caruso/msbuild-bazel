"""Restore, partitioning and external references."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:truth.bzl", "matching")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_layout", "msbuild_graph_output", "msbuild_graph_test")
load("//msbuild:graph.bzl", "msbuild_graph_generated", "msbuild_graph_runner")
load("//msbuild:toolchain.bzl", "msbuild_toolchain")
load("//msbuild/testing:defs.bzl", "msbuild_graph")
load(":helpers.bzl", "FAKE_SDK_PLATFORM", "action", "failure_test", "paths", "request")

def _sandbox_inputs_flag(env, target, expected_direct):
    build = action(target, "MSBuildGraph")
    for key, value in {"TZ": "UTC", "LANG": "C.UTF-8", "Deterministic": "true"}.items():
        env.expect.that_str(build.env.get(key, "")).equals(value)
    is_direct = "sandbox-action" in build.argv
    env.expect.that_bool(is_direct).equals(expected_direct)

def _sandbox_generated_input(env, targets):
    build = action(targets.app, "MSBuildGraph")
    env.expect.that_collection(build.argv).contains("sandbox-action")
    source = "tests/analysis/Produced.cs"
    env.expect.that_collection(paths(build.inputs)).contains(source)
    env.expect.that_bool(build.argv[build.argv.index("src/App/Mapped.cs") - 1].endswith("/" + source)).equals(True)
    lib = paths(action(targets.lib, "MSBuildGraph").inputs)
    env.expect.that_collection(lib).not_contains(source)
    prefix = "tests/analysis/mapped_partition_restore.restore/src/"
    env.expect.that_collection(lib).contains(prefix + "Lib/obj")
    env.expect.that_collection(lib).not_contains(prefix + "App/obj")
    env.expect.that_collection(paths(build.inputs)).contains(prefix + "App/obj")
    env.expect.that_collection(paths(action(targets.restore, "MSBuildGraphRestore").inputs)).not_contains(source)

def _xmldoc_mode(env, targets, expected):
    restore = action(targets.restore, "MSBuildGraphRestore")
    env.expect.that_str(restore.env.get("NUGET_XMLDOC_MODE", "")).equals(expected)

def _processor_budget(env, target, expected):
    inputs = paths(action(target, "MSBuildGraph").inputs)
    env.expect.that_collection(inputs).contains("tests/analysis/cpu_graph__app.contract.json")
    env.expect.that_collection(inputs).not_contains("tests/analysis/contract.json")
    settings = action(target, "MSBuildGraph").env
    env.expect.that_str(settings.get("DOTNET_PROCESSOR_COUNT", "")).equals(expected)
    env.expect.that_str(settings["RULES_MSBUILD_GRAPH_ARGS"]).equals(json.encode(["-p:Sample=direct"]))
    env.expect.that_bool("UNRELATED_ACTION_SETTING" in settings).equals(False)

def _unified_cache_restore_package_free(env, targets):
    restore = action(targets.restore, "MSBuildGraphRestore")
    env.expect.that_str(restore.env.get("RULES_MSBUILD_PARTITION_RESTORE", "")).equals("create")
    build = action(targets.app, "MSBuildGraph")
    env.expect.that_str(build.env.get("RULES_MSBUILD_PARTITION_RESTORE", "")).equals("apply")

def _independent_partition(env, targets):
    restore = paths(action(targets.restore, "MSBuildGraphRestore").inputs)
    build = paths(action(targets.app, "MSBuildGraph").inputs)
    env.expect.that_collection(restore).contains_at_least(["tests/analysis/App.csproj", "tests/analysis/sdk.txt"])
    env.expect.that_collection(restore).not_contains("tests/analysis/Source.cs")
    env.expect.that_collection(build).contains_at_least(["tests/analysis/Source.cs", "tests/analysis/sdk.txt"])
    dll = "tests/analysis/independent__app.graph/files/app/App.dll"
    env.expect.that_collection(paths(targets.project[DefaultInfo].files)).contains_exactly([dll])
    env.expect.that_collection(paths(action(targets.file, "Symlink").inputs)).contains_exactly([dll])
    env.expect.that_collection(paths(action(targets.directory, "MSBuildGraphOutput").inputs)).contains(dll)

def _connected_shared_restore_globs(env, targets):
    restore = paths(action(targets.restore, "MSBuildGraphRestore").inputs)
    app = paths(action(targets.app, "MSBuildGraph").inputs)
    env.expect.that_collection(restore).contains_at_least([
        "tests/analysis/App.csproj",
        "tests/analysis/Library.csproj",
        "tests/analysis/launcher-template.txt",
    ])
    env.expect.that_collection(restore).not_contains("tests/analysis/Source.cs")
    env.expect.that_collection(app).contains("tests/analysis/Source.cs")

def _locked_inputs(env, targets):
    prefix = "tests/analysis/locked_restore.restore/"
    restore = action(targets.restore, "MSBuildGraphRestore")
    env.expect.that_collection(paths(restore.inputs)).contains("tests/analysis/fixture.nupkg")
    env.expect.that_collection(paths(restore.inputs)).not_contains("tests/analysis/Source.cs")
    for target, expected in [(targets.app, ["app/obj", ".nuget/fixture/1.0.0"]), (targets.lib, ["lib/obj"])]:
        inputs = paths(action(target, "MSBuildGraph").inputs)
        env.expect.that_collection(inputs).not_contains("tests/analysis/fixture.nupkg")
        env.expect.that_collection([path.removeprefix(prefix) for path in inputs if path.startswith(prefix)]).contains_exactly(expected + ["managed-libraries"])

def _external_projects(env, targets):
    base = "tests/analysis/"
    root = base + "producer.graph/files/"
    compiler = paths(action(targets.consumer, "MSBuildGraph").inputs)
    env.expect.that_collection(compiler).contains_at_least([
        root + "obj/ref/Library.dll",
        base + "consumer.contract.json",
        base + "Library.csproj",
        base + "App.csproj",
        base + "Source.cs",
    ])
    for path in [root + "lib/Library.dll", root + "lib/Library.pdb", base + "Library.cs"]:
        env.expect.that_collection(compiler).not_contains(path)
    runtime = paths(action(targets.layout, "MSBuildGraphLayout").inputs)
    env.expect.that_collection(runtime).contains_at_least([
        root + "lib/Library.dll",
        root + "lib/Library.pdb",
        base + "consumer.graph/copies/app.json",
    ])
    env.expect.that_collection(runtime).not_contains(root + "obj/ref/Library.dll")
    env.expect.that_collection(paths(action(targets.producer, "MSBuildGraph").inputs)).not_contains(base + "Source.cs")
    env.expect.that_collection(paths(action(targets.fallback, "MSBuildGraph").inputs)).contains(base + "impl_producer.graph/files/lib/Library.dll")

def _partitions(env, targets):
    prefix = "tests/analysis/grouped__"
    env.expect.that_str(action(targets.app, "MSBuildGraph").env.get("RULES_MSBUILD_GRAPH_SINGLE_NODE", "")).equals("1")
    lib = prefix + "lib.graph/files/obj/ref/Library.dll"
    impl = prefix + "lib.graph/files/lib/Library.dll"
    app = prefix + "app.graph/files/app/App.dll"
    graph = targets.graph
    env.expect.that_collection(paths(graph[DefaultInfo].files)).contains_exactly(paths(targets.app[DefaultInfo].files) + paths(targets.lib[DefaultInfo].files))
    env.expect.that_collection(paths(graph[OutputGroupInfo].diagnostics)).contains_exactly([prefix + group + ".graph/report.json" for group in ["app", "lib"]])
    env.expect.that_collection(paths(graph[OutputGroupInfo].runner)).contains_exactly(["tests/analysis/Runner.dll"])
    env.expect.that_collection(paths(targets.reference[DefaultInfo].files)).contains_exactly([lib])
    env.expect.that_collection(paths(action(targets.app, "MSBuildGraph").inputs)).contains(lib)
    env.expect.that_collection(paths(action(targets.app, "MSBuildGraph").inputs)).not_contains(impl)
    env.expect.that_collection(paths(action(targets.lib, "MSBuildGraph").inputs)).not_contains("tests/analysis/Source.cs")
    runtime = paths(action(targets.launch, "MSBuildGraphRuntime").inputs)
    env.expect.that_collection(runtime).contains_at_least([impl, app])
    env.expect.that_collection(runtime).not_contains(lib)
    env.expect.that_collection(runtime).not_contains("tests/analysis/grouped.graph/workspace")
    workspace = action(graph, "MSBuildGraphWorkspace")
    env.expect.that_collection(paths(workspace.inputs)).contains_at_least([impl, lib, app, prefix + "app.graph/other", prefix + "lib.graph/other"])
    for part in [targets.app, targets.lib]:
        env.expect.that_collection([a.mnemonic for a in part[TestingAspectInfo].actions]).not_contains("MSBuildGraphWorkspace")

def _project_edges(env, targets):
    # Both branches need Leaf. Spare shares their partition but is unrelated.
    contract_action = action(targets.contracts, "MSBuildGraphContract")
    env.expect.that_collection(contract_action.argv).contains("select")
    env.expect.that_bool(any(["GraphBuild.dll" in arg for arg in contract_action.argv])).equals(False)
    plans = request(targets.contracts, ".selection.json")
    selection = [plan for output, plan in plans.items() if output.endswith("/diamond__app.contract.json")][0]
    env.expect.that_collection(selection["Projects"]).contains_exactly(["App.csproj", "Left.csproj", "Right.csproj", "Leaf.csproj"])
    env.expect.that_collection(selection["ExternalProjects"].keys()).contains_exactly(["Left.csproj", "Right.csproj", "Leaf.csproj"])
    inputs = paths(action(targets.app, "MSBuildGraph").inputs)
    env.expect.that_collection(inputs).not_contains("tests/analysis/diamond__branches.graph/files/Spare/Spare.dll")
    env.expect.that_collection(targets.root[TestingAspectInfo].actions).has_size(0)

def _deep_reference_inputs(env, targets):
    plans = request(targets.contracts, ".selection.json")
    selection = [plan for output, plan in plans.items() if output.endswith("/deep__app.contract.json")][0]
    external = selection["ExternalProjects"]
    env.expect.that_bool(external["Outer.csproj"]["ReferenceOnly"]).equals(True)
    env.expect.that_bool(external["Inner.csproj"]["ReferenceOnly"]).equals(True)
    env.expect.that_bool(external["Leaf.csproj"]["ReferenceOnly"]).equals(False)

    prefix = "tests/analysis/deep__"
    app_inputs = paths(action(targets.app, "MSBuildGraph").inputs)
    env.expect.that_collection(app_inputs).contains_at_least([
        prefix + "outer.graph/files/Outer/ref/Outer.dll",
        prefix + "outer.graph/references/Outer/Outer.dll.json",
        prefix + "inner.graph/files/Inner/ref/Inner.dll",
        prefix + "inner.graph/references/Inner/Inner.dll.json",
        prefix + "leaf.graph/files/Leaf/ref/Leaf.dll",
    ])
    for impl in [
        prefix + "outer.graph/files/Outer/Outer.dll",
        prefix + "inner.graph/files/Inner/Inner.dll",
        prefix + "leaf.graph/files/Leaf/Leaf.dll",
    ]:
        env.expect.that_collection(app_inputs).not_contains(impl)

    app_plan = request(targets.app, ".publication.json")
    env.expect.that_collection(app_plan["Indirect"].keys()).contains_exactly(["Inner.csproj", "Leaf.csproj"])
    outer_plan = request(targets.outer, ".publication.json")
    env.expect.that_collection(outer_plan["Versions"]["Outer/Outer.dll"].keys()).contains_exactly(["Inner.csproj"])
    inner_plan = request(targets.inner, ".publication.json")
    env.expect.that_collection(inner_plan["Versions"]["Inner/Inner.dll"].keys()).contains_exactly(["Leaf.csproj"])

    fallback_plans = request(targets.fallback_contracts, ".selection.json")
    fallback_external = [plan for output, plan in fallback_plans.items() if output.endswith("/deep_no_ref__app.contract.json")][0]["ExternalProjects"]
    env.expect.that_bool(fallback_external["Outer.csproj"]["ReferenceOnly"]).equals(False)
    env.expect.that_bool(fallback_external["Inner.csproj"]["ReferenceOnly"]).equals(False)

def _automatic_partitions(env, targets):
    prefix = "tests/analysis/"
    inputs = paths(action(targets.app, "MSBuildGraph").inputs)
    env.expect.that_collection(inputs).contains(prefix + "automatic__lib.graph/files/obj/ref/Library.dll")
    env.expect.that_collection(inputs).not_contains(prefix + "automatic__lib.graph/files/lib/Library.dll")
    for target in [targets.default, targets.small, targets.retained, targets.unsupported]:
        env.expect.that_collection(paths(action(target, "MSBuildGraph").inputs)).contains(prefix + "Source.cs")
    env.expect.that_collection(paths(targets.small_ref[DefaultInfo].files)).contains_exactly([prefix + "small.graph/files/obj/ref/Library.dll"])

def _starlark_contracts(env, targets):
    env.expect.that_collection([a.mnemonic for a in targets.contracts[TestingAspectInfo].actions]).not_contains("MSBuildGraphContract")
    env.expect.that_collection([a.mnemonic for a in targets.contracts[TestingAspectInfo].actions]).contains("FileWrite")
    app_inputs = paths(action(targets.app, "MSBuildGraph").inputs)
    env.expect.that_collection(app_inputs).contains("tests/analysis/starlark_part__app.contract.json")
    env.expect.that_collection(app_inputs).not_contains("tests/analysis/Library.cs")
    lib_inputs = paths(action(targets.lib, "MSBuildGraph").inputs)
    env.expect.that_collection(lib_inputs).not_contains("tests/analysis/Source.cs")

    # Split MTP test bypasses MSBuildGraphRuntime and uses runtimeLayout + entryFile.
    env.expect.that_collection([a.mnemonic for a in targets.mtp[TestingAspectInfo].actions]).not_contains("MSBuildGraphRuntime")
    launch = request(targets.mtp, ".launch.json")
    env.expect.that_bool(len(launch.get("runtimeLayout", [])) > 0).equals(True)
    env.expect.that_str(launch["runtimeHost"]["entryFile"]).contains("dotnet")

def _external_coverage(env, target):
    env.expect.that_collection(paths(target[InstrumentedFilesInfo].instrumented_files)).contains_at_least([
        "tests/analysis/Library.cs",
        "tests/analysis/Source.cs",
    ])
    data = request(target, ".launch.json")
    env.expect.that_str(data["testOptions"]["coverageSources"]["Library.cs"]).equals("tests/analysis/Library.cs")
    env.expect.that_str(data["testOptions"]["coverageSources"]["Source.cs"]).equals("tests/analysis/Source.cs")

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
        project_outputs = {"App.csproj|net10.0": ["app", "App.dll", "Exe"], "Library.csproj|net10.0": ["lib", "Library.dll", "Library"]},
        project_artifacts = {"Library.csproj|net10.0": ["obj/ref/Library.dll", "lib/Library.pdb"]},
        project_inputs = {"App.csproj": ["App.csproj", "Source.cs"], "Library.csproj": ["Library.csproj", "Library.cs"]},
        project_definitions = ["App.csproj", "Library.csproj"],
        project_references = {"App.csproj": ["Library.csproj"], "Library.csproj": []},
        runtime_copies = {"app": ["lib/Library.dll", "lib/Library.pdb"]},
    )
    groups = {"app": ["App.csproj"], "lib": ["Library.csproj"]}
    msbuild_toolchain(name = "restore_windows_sdk", dotnet = "dotnet", runner = "Runner.dll", sdk = ":sdk_files", runtime_identifier = "win-x64", tags = ["manual"])
    native.toolchain(name = "restore_windows_toolchain", toolchain = ":restore_windows_sdk", toolchain_type = "//msbuild:toolchain_type", tags = ["manual"])
    msbuild_graph(name = "forced_plain", cache_restore = True, **common)
    failure_test(name + "_plain_restore_posix", ":forced_plain_restore", "cache_restore requires a partition plan")
    analysis_test(
        name = name + "_plain_restore_windows",
        target = ":forced_plain_restore",
        config_settings = {"//command_line_option:extra_toolchains": [str(Label(":restore_windows_toolchain"))]},
        expect_failure = True,
        impl = lambda env, subject: env.expect.that_target(subject).failures().contains_predicate(matching.contains("cache_restore requires ordinary POSIX partitions")),
    )
    native.filegroup(name = "osx_sdk_files", srcs = [":sdk_files", "templates/optional.txt"], tags = ["manual"])
    msbuild_toolchain(name = "osx_sdk", dotnet = "dotnet", runner = "Runner.dll", sdk = ":osx_sdk_files", runtime_identifier = "osx-arm64", tags = ["manual"])
    native.toolchain(name = "osx_toolchain", toolchain = ":osx_sdk", toolchain_type = "//msbuild:toolchain_type", tags = ["manual"])
    msbuild_graph_runner(name = "osx_runner", tags = ["manual"])
    msbuild_graph_generated(
        name = "auto_sandbox_graph",
        partitions = groups,
        cache_restore = True,
        automatic_sandbox_inputs = True,
        **dict(boundary, source_root = "", runner = ":osx_runner", split_outputs = False),
    )
    analysis_test(
        name = name + "_sandbox_inputs_default_staged",
        target = ":auto_sandbox_graph__app",
        impl = lambda env, target: _sandbox_inputs_flag(env, target, False),
    )
    analysis_test(
        name = name + "_sandbox_inputs_flag_enabled",
        target = ":auto_sandbox_graph__app",
        config_settings = {
            "//command_line_option:extra_toolchains": [str(Label(":osx_toolchain"))],
            str(Label("//msbuild:sandbox_inputs")): True,
        },
        impl = lambda env, target: _sandbox_inputs_flag(env, target, True),
    )
    analysis_test(
        name = name + "_sandbox_inputs_flag_disabled",
        target = ":auto_sandbox_graph__app",
        config_settings = {
            "//command_line_option:extra_toolchains": [str(Label(":osx_toolchain"))],
            str(Label("//msbuild:sandbox_inputs")): False,
        },
        impl = lambda env, target: _sandbox_inputs_flag(env, target, False),
    )
    analysis_test(
        name = name + "_sandbox_inputs_linux_enabled",
        target = ":auto_sandbox_graph__app",
        config_settings = {
            str(Label("//msbuild:sandbox_inputs")): True,
        },
        impl = lambda env, target: _sandbox_inputs_flag(env, target, True),
    )
    analysis_test(
        name = name + "_sandbox_inputs_linux_disabled",
        target = ":auto_sandbox_graph__app",
        config_settings = {
            str(Label("//msbuild:sandbox_inputs")): False,
        },
        impl = lambda env, target: _sandbox_inputs_flag(env, target, False),
    )
    native.genrule(name = "produced_cs", outs = ["Produced.cs"], cmd = "touch $@", tags = ["manual"])
    app = "src/App/App.csproj"
    lib = "src/Lib/Library.csproj"
    mapped = dict(
        boundary,
        source_root = "",
        runner = ":adapter_runner",
        split_outputs = False,
        cache_restore = True,
        sandbox_inputs = True,
        partitions = {"app": [app], "lib": [lib]},
        project_inputs = {app: [app, "src/App/Mapped.cs"], lib: [lib]},
        project_definitions = [app, lib],
        project_references = {app: [lib], lib: []},
        project_outputs = {app + "|net10.0": ["app", "App.dll", "Exe"], lib + "|net10.0": ["lib", "Library.dll", "Library"]},
        project_artifacts = {lib + "|net10.0": ["obj/ref/Library.dll", "lib/Library.pdb"]},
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
    msbuild_graph_generated(
        name = "cpu_graph",
        args = ["-p:Sample=direct"],
        partitions = groups,
        sandbox_inputs = True,
        **dict(boundary, source_root = "", runner = ":adapter_runner", split_outputs = False),
    )
    analysis_test(
        name = name + "_processor_budget",
        target = ":cpu_graph__app",
        config_settings = {"//command_line_option:action_env": ["DOTNET_PROCESSOR_COUNT=1", "UNRELATED_ACTION_SETTING=ignore"]},
        impl = lambda env, target: _processor_budget(env, target, ""),
    )
    analysis_test(
        name = name + "_processor_budget_flag",
        target = ":cpu_graph__app",
        config_settings = {str(Label("//msbuild:env")): ["DOTNET_PROCESSOR_COUNT=1"]},
        impl = lambda env, target: _processor_budget(env, target, "1"),
    )
    msbuild_graph_generated(
        name = "unified_restore_graph",
        partitions = groups,
        cache_restore = True,
        **dict(boundary, source_root = "", split_outputs = False),
    )
    analysis_test(
        name = name + "_unified_cache_restore_package_free",
        targets = {"restore": ":unified_restore_graph_partition_restore", "app": ":unified_restore_graph__app"},
        impl = _unified_cache_restore_package_free,
    )
    msbuild_graph_generated(
        name = "independent",
        partitions = groups,
        cache_restore = True,
        shared_srcs = [],
        project_compile_globs = {"App.csproj": ["Source*.cs"]},
        **dict(boundary, source_root = "", project_references = {"App.csproj": [], "Library.csproj": []}, project_inputs = {"App.csproj": ["App.csproj"], "Library.csproj": ["Library.csproj"]}, runtime_copies = {}),
    )
    part = {"graph": ":independent__app", "tags": ["manual"]}
    msbuild_graph_output(name = "part_project", project = "App.csproj", **part)
    msbuild_graph_output(name = "part_file", path = "app/App.dll", **part)
    msbuild_graph_output(name = "part_directory", path = "app", directory = True, **part)
    msbuild_graph_output(name = "part_missing", path = "app/Other.dll", **part)
    failure_test(name + "_missing_partition_file", ":part_missing", "no workspace")
    msbuild_graph_binary(name = "part_missing_binary", assembly = "app/Other.dll", **part)
    failure_test(name + "_missing_partition_binary", ":part_missing_binary", "no workspace")
    analysis_test(
        name = name + "_independent_partition",
        targets = {"restore": ":independent__app__restore", "app": ":independent__app", "project": ":part_project", "file": ":part_file", "directory": ":part_directory"},
        impl = _independent_partition,
    )
    msbuild_graph_generated(
        name = "connected_shared_globs",
        partitions = groups,
        cache_restore = True,
        shared_srcs = ["launcher-template.txt"],
        project_compile_globs = {"App.csproj": ["Source*.cs", "launcher-template.txt"]},
        **dict(boundary, source_root = "", project_inputs = {"App.csproj": ["App.csproj"], "Library.csproj": ["Library.csproj"]}),
    )
    analysis_test(
        name = name + "_connected_shared_restore_globs",
        targets = {"restore": ":connected_shared_globs_partition_restore", "app": ":connected_shared_globs__app"},
        impl = _connected_shared_restore_globs,
    )
    msbuild_graph_generated(
        name = "locked_restore_bindings",
        bindings = [":task_tool"],
        partitions = groups,
        cache_restore = True,
        package_lock = ":package_lock",
        **dict(boundary, source_root = "", split_outputs = False),
    )
    failure_test(
        name + "_locked_restore_bindings",
        ":locked_restore_bindings_restore",
        "cache_restore requires an ordinary POSIX Build with a synchronized package lock",
    )
    msbuild_graph_generated(name = "grouped", partitions = groups, automatic_partitions = {"ignored": ["Missing.csproj"]}, **dict(boundary, split_outputs = False))
    locked = dict(
        cache_restore = True,
        package_lock = ":package_lock",
        partitions = {"app": ["app/App.csproj"], "lib": ["lib/Library.csproj"]},
        project_outputs = {"app/App.csproj|net10.0": ["app", "App.dll", "Exe"], "lib/Library.csproj|net10.0": ["lib", "Library.dll", "Library"]},
        project_artifacts = {"lib/Library.csproj|net10.0": ["obj/ref/Library.dll", "lib/Library.pdb"]},
        project_inputs = {"app/App.csproj": ["Source.cs"], "lib/Library.csproj": []},
        project_packages = {"app/App.csproj": ["fixture/1.0.0"], "lib/Library.csproj": []},
        project_references = {"app/App.csproj": ["lib/Library.csproj"], "lib/Library.csproj": []},
        source_root = "tests/analysis",
        restore_compile_inputs = ["Source.cs"],
        **common,
    )
    for case, projects in {
        "duplicate": ["app/App.csproj", "app/Other.csproj"],
        "nested": ["app/obj/generated/Other.csproj", "app/App.csproj"],
        "marker": ["managed-libraries/App.csproj"],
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
    analysis_test(
        name = name + "_restore_environment",
        targets = {"restore": ":locked_restore"},
        config_settings = {str(Label("//msbuild:env")): ["NUGET_XMLDOC_MODE=skip"]},
        impl = lambda env, targets: _xmldoc_mode(env, targets, "skip"),
    )
    analysis_test(
        name = name + "_xmldoc_ignores_action_env",
        targets = {"restore": ":locked_restore"},
        config_settings = {"//command_line_option:action_env": ["NUGET_XMLDOC_MODE=skip"]},
        impl = lambda env, targets: _xmldoc_mode(env, targets, ""),
    )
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
    deep_common = dict(
        common,
        partitions = {"app": ["App.csproj"], "outer": ["Outer.csproj"], "inner": ["Inner.csproj"], "leaf": ["Leaf.csproj"]},
        project_outputs = {p + ".csproj|net10.0": [p, p + ".dll", "Exe" if p == "App" else "Library"] for p in deep_projects},
        project_inputs = {p + ".csproj": [] for p in deep_projects},
        project_references = {
            "App.csproj": ["Outer.csproj"],
            "Outer.csproj": ["Inner.csproj"],
            "Inner.csproj": ["Leaf.csproj"],
            "Leaf.csproj": [],
        },
        reference_inputs = True,
        resolve_external_dependencies = True,
    )
    msbuild_graph_generated(
        name = "deep",
        project_artifacts = {p + ".csproj|net10.0": ["" if p == "App" else p + "/ref/" + p + ".dll", ""] for p in deep_projects},
        **deep_common,
    )
    msbuild_graph_generated(
        name = "deep_no_ref",
        project_artifacts = {p + ".csproj|net10.0": ["" if p in ["App", "Leaf"] else p + "/ref/" + p + ".dll", ""] for p in deep_projects},
        **deep_common,
    )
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
    planned = dict(boundary, automatic_partitions = groups, split_outputs = False)
    msbuild_graph_generated(name = "automatic", partitions = "auto", **planned)
    msbuild_graph_generated(name = "ordinary", **planned)
    msbuild_graph_generated(name = "retained_auto", partitions = "auto", retain_intermediates = True, **planned)
    msbuild_graph_generated(name = "unsupported_auto", partitions = "auto", **dict(planned, project_references = {}))
    msbuild_graph_generated(name = "small", partitions = "auto", **dict(boundary, split_outputs = False))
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
    msbuild_graph_binary(name = "grouped_app", project = "App.csproj", graph = ":grouped", tags = ["manual"])
    analysis_test(name = name + "_partitions", targets = {"graph": ":grouped", "app": ":grouped__app", "lib": ":grouped__lib", "reference": ":grouped_ref", "launch": ":grouped_app"}, impl = _partitions)
    starlark_contract = json.encode({
        "Version": 2,
        "Entry": "App.csproj",
        "Entries": ["App.csproj"],
        "SdkVersion": "11.0.101",
        "Properties": {"Configuration": "Release"},
        "SharedInputs": [],
        "DefinitionDigests": {"App.csproj": "0" * 64, "Library.csproj": "1" * 64},
        "Projects": {
            "App.csproj": {"Inputs": [], "OutputDirectories": [], "Configurations": [{"Properties": {"Configuration": "Release"}, "Inputs": ["App.csproj", "Source.cs"], "OutputDirectories": ["app"], "ReferenceBoundary": True}]},
            "Library.csproj": {"Inputs": [], "OutputDirectories": [], "Configurations": [{"Properties": {"Configuration": "Release"}, "Inputs": ["Library.csproj", "Library.cs"], "OutputDirectories": ["lib"], "ReferenceBoundary": True}]},
        },
        "PartitionReferences": {"App.csproj": ["Library.csproj"], "Library.csproj": []},
    })
    msbuild_graph_generated(
        name = "starlark_part",
        partitions = groups,
        contract_json = starlark_contract,
        shared_srcs = [],
        managed_sdk = True,
        **dict(boundary, source_root = "", split_outputs = False),
    )
    msbuild_graph_test(name = "split_mtp", graph = ":selected", project = "App.csproj", test_protocol = "mtp", tags = ["manual"])
    analysis_test(
        name = name + "_starlark_contracts_and_split_mtp",
        targets = {"contracts": ":starlark_part__contracts", "app": ":starlark_part__app", "lib": ":starlark_part__lib", "mtp": ":split_mtp"},
        impl = _starlark_contracts,
        config_settings = FAKE_SDK_PLATFORM,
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
