"""Launch, layout, publication and output selection."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:truth.bzl", "matching")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild:defs.bzl", "MSBuildProductInfo", "MSBuildRuntimeInfo", "msbuild_graph_binary", "msbuild_graph_layout", "msbuild_graph_output", "msbuild_graph_test", "msbuild_layout", "msbuild_runtime", "msbuild_runtime_layout")
load("//msbuild:graph.bzl", "msbuild_graph_generated")
load("//msbuild/testing:defs.bzl", "msbuild_graph")
load(":helpers.bzl", "FAKE_SDK_PLATFORM", "action", "failure_test", "paths", "request")

def _publication(env, targets):
    products = "tests/analysis/graph.graph/workspace"
    report = "tests/analysis/graph.graph/report.json"
    env.expect.that_collection(paths(targets.graph[DefaultInfo].files)).contains_exactly([products])
    env.expect.that_collection(paths(targets.graph[OutputGroupInfo].diagnostics)).contains_exactly([report])
    env.expect.that_collection(paths(action(targets.graph, "MSBuildGraph").outputs)).contains_exactly([products, report])
    for target, mnemonic in [(targets.file, "MSBuildGraphOutput"), (targets.app, "MSBuildGraphRuntime")]:
        inputs = paths(action(target, mnemonic).inputs)
        env.expect.that_collection(inputs).contains(products)
        env.expect.that_collection(inputs).not_contains(report)
    root = "tests/analysis/diagnostic.graph/"
    env.expect.that_collection(paths(targets.diagnostic[OutputGroupInfo].diagnostics)).contains_exactly([root + "report.json", root + "report.binlog"])
    diagnostic = action(targets.diagnostic, "MSBuildGraph")
    env.expect.that_collection(paths(diagnostic.outputs)).contains(root + "report.binlog")
    env.expect.that_str(diagnostic.env.get("RULES_MSBUILD_GRAPH_BINLOG")).equals("1")
    env.expect.that_bool("RULES_MSBUILD_GRAPH_BINLOG" in action(targets.graph, "MSBuildGraph").env).equals(False)
    env.expect.that_collection(paths(targets.diagnostic[OutputGroupInfo].intermediates)).contains_exactly([root + "intermediates"])
    inputs = paths(action(targets.intermediate, "MSBuildGraphOutput").inputs)
    env.expect.that_collection(inputs).contains(root + "intermediates")
    env.expect.that_collection(inputs).not_contains(root + "workspace")
    env.expect.that_collection(inputs).not_contains(root + "report.json")

def _split_outputs(env, target):
    root = "tests/analysis/split.graph/"
    files = [root + "files/" + path for path in ["bin/App.dll", "bin/App.pdb", "obj/ref/App.dll"]]
    products = files + [root + "extras/bin", root + "other"]
    env.expect.that_collection(paths(target[DefaultInfo].files)).contains_exactly(products)
    build = action(target, "MSBuildGraph")
    env.expect.that_collection(paths(build.outputs)).contains_exactly(products + [root + "report.json"])
    env.expect.that_collection(paths(build.inputs)).contains("tests/analysis/split.publication.json")
    env.expect.that_collection(paths(action(target, "MSBuildGraphWorkspace").inputs)).contains_at_least(products)
    env.expect.that_collection(paths(target[OutputGroupInfo].workspace)).contains_exactly([root + "workspace"])

def _artifact_consumers(env, targets):
    root = "tests/analysis/selected.graph/"
    dll = root + "files/app/App.dll"
    pdb = root + "files/app/App.pdb"
    ref = root + "files/obj/ref/App.dll"
    env.expect.that_collection(paths(targets.reference[DefaultInfo].files)).contains_exactly([ref])
    env.expect.that_collection(paths(targets.implementation[DefaultInfo].files)).contains_exactly([dll])
    env.expect.that_collection(paths(targets.symbols[DefaultInfo].files)).contains_exactly([pdb])
    for target in [targets.reference, targets.implementation, targets.symbols]:
        env.expect.that_collection(target[TestingAspectInfo].actions).has_size(0)
    for target, source in [(targets.file, ref), (targets.dll, dll), (targets.pdb, pdb)]:
        env.expect.that_collection([a.mnemonic for a in target[TestingAspectInfo].actions]).contains_exactly(["Symlink"])
        link = action(target, "Symlink")
        env.expect.that_collection(paths(link.inputs)).contains_exactly([source])
        env.expect.that_collection(paths(link.outputs)).contains_exactly(paths(target[DefaultInfo].files))
        env.expect.that_collection(paths(link.outputs)).contains_exactly(["tests/analysis/" + target.label.name + "/" + source.rsplit("/", 1)[-1]])

    # A copy-local file can be missing or modified. Only the composed
    # workspace can tell us which bytes the SDK actually put there.
    copy = action(targets.copy, "MSBuildGraphOutput")
    env.expect.that_collection(paths(copy.inputs)).contains(root + "workspace")
    framework = action(targets.framework, "MSBuildRuntimeLayout")
    env.expect.that_collection([path for path in paths(framework.inputs) if path.startswith(root)]).contains_exactly([
        root + "extras/lib",
        root + "files/lib/Lib.dll",
    ])
    for target, mnemonic in [
        (targets.app, "MSBuildGraphRuntime"),
        (targets.test, "MSBuildGraphRuntime"),
        (targets.layout, "MSBuildGraphLayout"),
        (targets.combined, "MSBuildGraphLayout"),
        (targets.directory, "MSBuildGraphOutput"),
    ]:
        inputs = [path for path in paths(action(target, mnemonic).inputs) if path.startswith(root)]
        expected = [dll, pdb, root + "extras/app", root + "files/lib/Lib.dll", root + "copies/app.json"]
        env.expect.that_collection(inputs).contains_exactly(expected)

def _direct_runtime_runfiles(env, targets):
    host = targets.host[MSBuildRuntimeInfo]
    data = ["tests/analysis/payload.txt", "tests/analysis/Source.cs"]
    layout = "tests/analysis/direct_host_layout.layout"
    env.expect.that_collection(paths(targets.host[DefaultInfo].files)).contains_exactly([layout] + data)
    env.expect.that_collection(paths(host.files)).contains_exactly([layout] + data)
    host_files = paths(targets.sdk[DefaultInfo].files) + data
    env.expect.that_collection(paths(host.runfiles_host.files)).contains_exactly(host_files)
    app = targets.app[DefaultInfo]
    runfiles = paths(app.default_runfiles.files)
    env.expect.that_collection(runfiles).contains("tests/analysis/dotnet")
    env.expect.that_collection(runfiles).contains_at_least(host_files)
    env.expect.that_collection(runfiles).not_contains("tests/analysis/direct_host_layout.layout")
    env.expect.that_collection([a.mnemonic for a in targets.app[TestingAspectInfo].actions]).not_contains("MSBuildGraphRuntime")

def _launch(env, targets):
    host = targets.host[MSBuildRuntimeInfo]
    env.expect.that_collection(targets.app[DefaultInfo].default_runfiles.files.to_list()).contains_at_least(host.files.to_list())
    env.expect.that_collection(paths(targets.app[DefaultInfo].default_runfiles.files)).not_contains("tests/analysis/Runner.dll")

def _executable_launch(env, targets, direct_expected = True):
    host = targets.host[MSBuildRuntimeInfo]
    app = targets.app[DefaultInfo]
    runtime = action(targets.app, "MSBuildGraphRuntime").outputs.to_list()
    direct = getattr(host, "runfiles_host", None)
    env.expect.that_bool(direct != None).equals(direct_expected)
    if direct:
        env.expect.that_collection(app.default_runfiles.files.to_list()).not_contains(host.directory)
    expected_host = direct.files.to_list() if direct else host.files.to_list()

    # Exact membership rejects helper runtime/support files and launch requests.
    env.expect.that_collection(app.default_runfiles.files.to_list()).contains_exactly(runtime + expected_host + [app.files_to_run.executable])
    env.expect.that_collection(paths(app.default_runfiles.files)).not_contains("tests/analysis/Runner.dll")
    if not direct:
        env.expect.that_collection(paths(app.default_runfiles.files)).not_contains("tests/analysis/dotnet")

def _static_runtime(env, targets):
    _executable_launch(env, targets)
    host = targets.host[MSBuildRuntimeInfo]
    env.expect.that_collection(paths(host.runfiles_host.files)).contains_exactly([
        "tests/analysis/dotnet",
        "tests/analysis/host/fxr/mock",
        "tests/analysis/shared/Microsoft.NETCore.App/mock",
        "tests/analysis/payload.txt",
    ])
    env.expect.that_collection(paths(targets.host[DefaultInfo].files)).contains_exactly([
        "tests/analysis/smoke_host_layout.layout",
        "tests/analysis/payload.txt",
    ])

def _combined_layout(env, target):
    layout = action(target, "MSBuildGraphLayout")
    env.expect.that_collection(paths(layout.inputs)).contains("tests/analysis/graph.graph/workspace")
    env.expect.that_bool(request(target, ".layout.json")["output"].endswith("combined_export.layout")).equals(True)

def _selected_layout(env, target):
    layout = action(target, "MSBuildGraphLayout")
    env.expect.that_collection(layout.argv).contains("layout")
    env.expect.that_bool(any(["tests/analysis/multiple_frameworks.graph/workspace/bin/net10.0/App.dll" in arg for arg in layout.argv])).equals(True)

def _sdk_product(env, target):
    info = target[platform_common.ToolchainInfo].product
    env.expect.that_str(info.sdk_version).equals("11.0.101")
    env.expect.that_str(info.runtime_version).equals("11.0.0")
    env.expect.that_str(info.integrity).equals("mock")
    env.expect.that_bool(info.signed == None and info.ready_to_run == None).equals(True)

def _product(env, target):
    info = target[MSBuildProductInfo]
    env.expect.that_str(info.runtime_version).equals("10.0.0")
    env.expect.that_str(info.runtime_identifier).equals("linux-arm64")
    env.expect.that_collection(info.frameworks).contains_exactly(["Microsoft.NETCore.App"])
    env.expect.that_bool(info.ready_to_run).equals(False)
    env.expect.that_bool(info.signed).equals(False)
    env.expect.that_str(target[MSBuildRuntimeInfo].version).equals(info.runtime_version)

def _web_layout(env, target):
    info = target[MSBuildProductInfo]
    env.expect.that_collection(info.frameworks).contains_exactly(["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"])
    env.expect.that_str(info.source_revision).equals("web")
    env.expect.that_bool(info.ready_to_run).equals(False)
    data = request(target, ".runtime-layout.json")["receipt"]
    env.expect.that_str(data["metadata"]["baseSourceCommit"]).equals("core")
    env.expect.that_str(data["path"]).equals("web.json")
    options = request(target, ".runtimeconfig.json")["runtimeOptions"]
    env.expect.that_str(options["rollForward"]).equals("LatestPatch")
    env.expect.that_str(options["framework"]["name"]).equals("Microsoft.NETCore.App")
    env.expect.that_str(options["framework"]["version"]).equals("10.0.0")
    env.expect.that_collection(paths(action(target, "MSBuildRuntimeLayout").inputs)).contains("tests/analysis/framework_layout.layout")

def _runtime_layout(env, target):
    layout = action(target, "MSBuildRuntimeLayout")
    env.expect.that_collection(paths(layout.inputs)).contains_at_least(["tests/analysis/framework_graph.graph/workspace", "tests/analysis/contract.json", "tests/analysis/dotnet"])
    env.expect.that_collection(paths(layout.inputs)).contains_at_least([
        "tests/analysis/framework_layout.metadata/" + file
        for file in [".version", "Microsoft.NETCore.App.deps.json", "Microsoft.NETCore.App.runtimeconfig.json"]
    ])
    receipt = request(target, ".runtime-layout.json")["receipt"]
    env.expect.that_str(receipt["sha256"]["graphContractSha256"]).equals("tests/analysis/contract.json")
    data = receipt["metadata"]
    env.expect.that_str(data["managed"]["App.dll"]["path"]).equals("bin/Release/net10.0/App.dll")
    env.expect.that_str(data["native"]["dotnet"]["path"]).equals("dotnet")
    env.expect.that_str(data["framework"]).equals("10.0.0")
    options = request(target, ".runtimeconfig.json")["runtimeOptions"]
    env.expect.that_collection(options.keys()).contains_exactly(["tfm"])
    env.expect.that_str(options["tfm"]).equals("net10.0")
    deps = request(target, ".deps.json")
    target_name = ".NETCoreApp,Version=v10.0/linux-arm64"
    env.expect.that_str(deps["runtimeTarget"]["name"]).equals(target_name)
    assets = deps["targets"][target_name]["Microsoft.NETCore.App.Runtime.linux-arm64/10.0.0"]
    env.expect.that_collection(assets["runtime"].keys()).contains_exactly(["App.dll"])
    env.expect.that_collection(assets["native"].keys()).contains_exactly([])

def _coverage(env, target):
    env.expect.that_collection(paths(target[InstrumentedFilesInfo].instrumented_files)).contains("tests/analysis/Source.cs")
    data = request(target, ".launch.json")
    env.expect.that_str(data["testOptions"]["coverage"]).equals("coverlet")
    env.expect.that_str(data["testOptions"]["coverageSources"]["tests/analysis/Source.cs"]).equals("tests/analysis/Source.cs")

def layouts_tests(name, common):
    """Register output checks for the shared graph fixtures.

    Args:
        name: Test name prefix.
        common: Shared graph attributes.
    """

    msbuild_runtime(name = "source_host", layout = ":tool_layout", entry_point = "corerun", launch_mode = "corerun", tags = ["manual"])
    msbuild_graph_binary(name = "app", graph = ":graph", project = "App.csproj", runtime_host = ":source_host", tags = ["manual"])
    analysis_test(name = name + "_launch", targets = {"host": ":source_host", "app": ":app"}, impl = _launch)
    msbuild_layout(name = "smoke_host_layout", paths = {path: path for path in ["dotnet", "host/fxr/mock", "shared/Microsoft.NETCore.App/mock"]}, tags = ["manual"])
    msbuild_runtime(name = "smoke_host", layout = ":smoke_host_layout", entry_point = "dotnet", runtime_identifier = "linux-arm64", version = "11.0.0", data = ["payload.txt"], tags = ["manual"])
    msbuild_graph_test(name = "coverage_test", graph = ":graph", project = "App.csproj", test_protocol = "mtp", test_coverage = "coverlet", tags = ["manual"])
    analysis_test(name = name + "_coverage", target = ":coverage_test", impl = _coverage, config_settings = FAKE_SDK_PLATFORM | {"//command_line_option:collect_code_coverage": True})
    msbuild_layout(name = "direct_host_layout", paths = {"dotnet": "dotnet"}, tags = ["manual"])
    native.filegroup(name = "runtime_data_leaf", srcs = ["payload.txt"], tags = ["manual"])
    native.filegroup(name = "runtime_data_transitive", srcs = [":runtime_data_leaf", "Source.cs"], tags = ["manual"])
    msbuild_runtime(
        name = "direct_host",
        layout = ":direct_host_layout",
        runfiles_entry = "dotnet",
        runfiles_files = [":sdk_files", "dotnet"],
        data = [":runtime_data_leaf", ":runtime_data_transitive", "payload.txt"],
        entry_point = "dotnet",
        runtime_identifier = "linux-arm64",
        version = "11.0.0",
        tags = ["manual"],
    )
    msbuild_graph_binary(
        name = "direct_runfiles_app",
        graph = ":selected",
        project = "App.csproj",
        runtime_host = ":direct_host",
        native_runfiles = True,
        tags = ["manual"],
    )
    analysis_test(
        name = name + "_direct_runtime_runfiles",
        targets = {"app": ":direct_runfiles_app", "host": ":direct_host", "sdk": ":sdk_files"},
        config_settings = {"//command_line_option:platforms": "@platforms//host"},
        impl = _direct_runtime_runfiles,
    )
    msbuild_runtime(
        name = "invalid_runfiles_root",
        layout = ":direct_host_layout",
        runfiles_entry = "host/fxr/mock",
        runfiles_files = [":sdk_files"],
        entry_point = "mock",
        tags = ["manual"],
    )
    failure_test(name + "_runfiles_root", ":invalid_runfiles_root", "runfiles_files must be rooted beside runfiles_entry")
    msbuild_graph_test(name = "registered_smoke", graph = ":graph", project = "App.csproj", tags = ["manual"])
    analysis_test(
        name = name + "_coverage_executable_enabled",
        target = ":registered_smoke",
        expect_failure = True,
        config_settings = {
            "//command_line_option:collect_code_coverage": True,
            "//command_line_option:instrument_test_targets": False,
        },
        impl = lambda env, subject: env.expect.that_target(subject).failures().contains_predicate(matching.contains("Instrumented coverage requires the mtp or vstest test protocol")),
    )
    analysis_test(name = name + "_registered_executable_launch", targets = {"host": ":fake_runtime", "app": ":registered_smoke"}, impl = _executable_launch)
    msbuild_graph_test(name = "writable_smoke", graph = ":graph", project = "App.csproj", runtime_host = ":smoke_host", tags = ["manual"])
    analysis_test(name = name + "_writable_launch", targets = {"host": ":smoke_host", "app": ":writable_smoke"}, impl = _static_runtime)
    for case, extra in [
        ("renamed", {"payload.txt": "host/fxr/renamed"}),
        ("tree", {":tree": "shared"}),
        ("duplicate", {"payload.txt": "dotnet"}),
    ]:
        layout = "fallback_" + case
        msbuild_layout(name = layout, paths = {"dotnet": "dotnet"} | extra, tags = ["manual"])
        msbuild_runtime(name = layout + "_host", layout = ":" + layout, entry_point = "dotnet", tags = ["manual"])
        msbuild_graph_test(name = layout + "_test_app", graph = ":graph", project = "App.csproj", runtime_host = ":" + layout + "_host", tags = ["manual"])
        analysis_test(name = name + "_" + layout, targets = {"host": ":" + layout + "_host", "app": ":" + layout + "_test_app"}, impl = lambda env, targets: _executable_launch(env, targets, direct_expected = False))
    for case, attrs, message in [
        ("sharding", {"shard_count": 2}, "Executable tests do not yet support sharding"),
        ("diagnostics", {"test_diagnostics": True}, "test_diagnostics currently requires VSTest"),
        ("allow_empty", {"allow_empty_tests": True}, "Executable tests do not support"),
        ("filter", {"test_filter_argument": "--filter"}, "Executable tests do not support"),
        ("runner", {"test_runner": {":package": "Runner.dll"}}, "test_runner and test_adapters are only supported by VSTest"),
        ("adapters", {"test_adapters": {":package": "Runner.dll"}}, "test_runner and test_adapters are only supported by VSTest"),
    ]:
        msbuild_graph_test(name = "invalid_executable_" + case, **dict({"graph": ":graph", "project": "App.csproj", "runtime_host": ":smoke_host", "tags": ["manual"]}, **attrs))
        failure_test(name + "_executable_" + case, ":invalid_executable_" + case, message)
    msbuild_graph_layout(name = "export", graph = ":graph", project = "App.csproj", tags = ["manual"])
    msbuild_graph_layout(name = "combined_export", graph = ":graph", projects = {"App.csproj|net10.0": "app"}, tags = ["manual"])
    analysis_test(name = name + "_combined_layout", target = ":combined_export", impl = _combined_layout)
    msbuild_graph(name = "framework_graph", project_outputs = {"App.csproj|net10.0": ["bin/Release/net10.0", "App.dll", "Library"]}, **common)
    runtime_attrs = {"graph": ":framework_graph", "projects": ["App.csproj|net10.0"], "native": {"dotnet": "dotnet"}, "version": "10.0.0", "target_framework": "net10.0", "target_framework_moniker": ".NETCoreApp,Version=v10.0", "runtime_identifier": "linux-arm64", "tags": ["manual"]}
    msbuild_runtime_layout(name = "framework_layout", provenance = json.encode({"sourceCommit": "core", "readyToRun": False, "signed": False}), **runtime_attrs)
    web_attrs = dict(runtime_attrs, native = {}, base_layout = ":framework_layout", framework_name = "Microsoft.AspNetCore.App", build_info = "web.json", provenance = json.encode({"sourceCommit": "web", "readyToRun": False}))
    msbuild_runtime_layout(name = "web_layout", **web_attrs)
    analysis_test(name = name + "_web_layout", target = ":web_layout", impl = _web_layout)
    for case, attrs, message in [
        ("web_version", {"version": "11.0.0"}, "Base runtime version does not match"),
        ("web_platform", {"runtime_identifier": "linux-x64"}, "Base runtime platform does not match"),
        ("web_frameworks", {"base_layout": ":web_layout"}, "ASP.NET Core requires a Microsoft.NETCore.App base layout"),
    ]:
        msbuild_runtime_layout(name = case, **dict(web_attrs, **attrs))
        failure_test(name + "_" + case, ":" + case, message)
    msbuild_runtime(name = "framework_host", layout = ":framework_layout", entry_point = "dotnet", tags = ["manual"])
    analysis_test(name = name + "_sdk_product", target = ":fake_sdk", impl = _sdk_product)
    analysis_test(name = name + "_product", target = ":framework_host", impl = _product)
    for case, attrs, message in [
        ("runtime_version", {"version": "11.0.0"}, "Runtime version does not match"),
        ("runtime_platform", {"runtime_identifier": "linux-x64"}, "Runtime platform does not match"),
        ("runtime_provenance", {"source_revision": "fake"}, "Runtime metadata is inherited"),
    ]:
        msbuild_runtime(name = case, layout = ":framework_layout", entry_point = "dotnet", tags = ["manual"], **attrs)
        failure_test(name + "_" + case, ":" + case, message)
    analysis_test(name = name + "_runtime_layout", target = ":framework_layout", impl = _runtime_layout)
    for case, attrs, message in [
        ("runtime_signing", {"provenance": json.encode({"signed": "false"})}, "Runtime provenance requires a boolean"),
        ("runtime_missing", {"projects": ["missing|net10.0"]}, "Unknown runtime graph project"),
        ("runtime_duplicate", {"projects": ["App.csproj|net10.0", "App.csproj|net10.0"]}, "Duplicate runtime assembly"),
        ("runtime_escape", {"native": {"dotnet": "../dotnet"}}, "Runtime layout requires a safe"),
        ("runtime_build_info", {"build_info": "../escape"}, "Runtime layout requires a safe"),
        ("runtime_build_id", {"build_id": "first\nsecond"}, "Runtime build ID must be one line"),
    ]:
        msbuild_runtime_layout(name = case, **dict(runtime_attrs, **attrs))
        failure_test(name + "_" + case, ":" + case, message)
    for case, attrs, message in [
        ("layout_empty", {"projects": {}}, "Graph layout requires exactly one of project or projects"),
        ("layout_both", {"project": "App.csproj", "projects": {"App.csproj|net10.0": "."}}, "Graph layout requires exactly one of project or projects"),
        ("layout_missing", {"projects": {"Missing.csproj|net10.0": "."}}, "Unknown configured graph layout project"),
        ("layout_escape", {"projects": {"App.csproj|net10.0": "../outside"}}, "Graph layout destination must be a safe"),
    ]:
        msbuild_graph_layout(name = case, graph = ":graph", tags = ["manual"], **attrs)
        failure_test(name + "_" + case, ":" + case, message)
    msbuild_graph_output(name = "file", graph = ":graph", path = "bin/Release/net10.0/App.dll", tags = ["manual"])
    msbuild_graph_generated(
        name = "split",
        split_outputs = True,
        project_outputs = {"App.csproj|net10.0": ["bin", "App.dll", "Exe"]},
        project_artifacts = {"App.csproj|net10.0": ["obj/ref/App.dll", "bin/App.pdb"]},
        **common,
    )
    analysis_test(name = name + "_split_outputs", target = ":split", impl = _split_outputs)
    for suffix, extras in [
        ("repeat", ["Extra.dll", "Extra.dll"]),
        ("implicit", ["App.deps.json"]),
    ]:
        target = "duplicate_metadata_" + suffix
        msbuild_graph_generated(
            name = target,
            split_outputs = True,
            project_outputs = {"App.csproj|net10.0": ["app", "App.dll", "Exe"]},
            project_artifacts = {"App.csproj|net10.0": ["", ""]},
            runfiles_extras = {"app": extras},
            **common,
        )
        msbuild_graph_binary(name = target + "_app", graph = ":" + target, project = "App.csproj", native_runfiles = True, tags = ["manual"])
        failure_test(name + "_" + target, ":" + target + "_app", "Invalid or duplicate runfile metadata")
    msbuild_graph_generated(
        name = "selected",
        split_outputs = True,
        project_outputs = {"App.csproj|net10.0": ["app", "App.dll", "Exe"], "Sibling.csproj|net10.0": ["sibling", "Sibling.dll", "Library"], "Lib.csproj|net10.0": ["lib", "Lib.dll", "Library"]},
        runtime_copies = {"app": ["lib/Lib.dll"]},
        project_artifacts = {"App.csproj|net10.0": ["obj/ref/App.dll", "app/App.pdb"]},
        **common,
    )
    msbuild_runtime_layout(name = "artifact_framework", **dict(runtime_attrs, graph = ":selected", projects = ["Lib.csproj|net10.0"]))
    selected = {"graph": ":selected", "tags": ["manual"]}
    for artifact in ["implementation", "reference", "symbols"]:
        msbuild_graph_output(name = "artifact_" + artifact, project = "App.csproj", artifact = artifact, **selected)
    msbuild_graph_output(name = "artifact_file", path = "obj/ref/App.dll", **selected)
    msbuild_graph_output(name = "artifact_dll", path = "app/App.dll", **selected)
    msbuild_graph_output(name = "artifact_pdb", path = "app/App.pdb", **selected)
    msbuild_graph_output(name = "artifact_copy", path = "app/Lib.dll", **selected)
    msbuild_graph_output(name = "artifact_directory", path = "app", directory = True, **selected)
    msbuild_graph_layout(name = "artifact_layout", project = "App.csproj", **selected)
    msbuild_graph_layout(name = "artifact_combined", projects = {"App.csproj|net10.0": "dest"}, **selected)
    msbuild_graph_binary(name = "artifact_app", project = "App.csproj", **selected)
    msbuild_graph_test(name = "artifact_test", project = "App.csproj", **selected)
    analysis_test(name = name + "_artifact_consumers", targets = {kind: ":artifact_" + kind for kind in ["reference", "implementation", "symbols", "file", "dll", "pdb", "copy", "directory", "app", "test", "layout", "combined", "framework"]}, impl = _artifact_consumers)
    for case, copies, message in [
        ("ref_copy", ["obj/ref/App.dll"], "Expected a declared implementation or symbol"),
        ("shadow_copy", ["app/App.dll"], "Conflicting runtime copy"),
    ]:
        msbuild_graph_generated(
            name = case,
            split_outputs = True,
            project_outputs = {"App|net10.0": ["app", "App.dll", "Exe"]},
            project_artifacts = {"App|net10.0": ["obj/ref/App.dll", ""]},
            runtime_copies = {"app": copies},
            **common,
        )
        failure_test(name + "_" + case, ":" + case, message)

    msbuild_graph_output(name = "absent_ref", project = "Sibling.csproj", artifact = "reference", **selected)
    failure_test(name + "_absent_ref", ":absent_ref", "Missing reference")
    msbuild_graph_output(name = "mixed_selection", path = "app/App.dll", project = "App.csproj", **selected)
    failure_test(name + "_mixed_selection", ":mixed_selection", "Project artifact selection requires")
    msbuild_graph(name = "nested_outputs", split_outputs = True, project_outputs = {"A|net10.0": ["bin", "A.dll", "Exe"], "B|net10.0": ["bin/b", "B.dll", "Library"]}, **common)
    failure_test(name + "_nested_outputs", ":nested_outputs", "Nested project output directories")
    msbuild_graph(name = "diagnostic", debug_binlog = True, retain_intermediates = True, **common)
    msbuild_graph_output(name = "intermediate", graph = ":diagnostic", intermediate = True, path = "obj/Generated.cs", tags = ["manual"])
    analysis_test(name = name + "_publication", targets = {"graph": ":graph", "file": ":file", "app": ":app", "diagnostic": ":diagnostic", "intermediate": ":intermediate"}, impl = _publication)
    msbuild_graph_output(name = "no_intermediates", graph = ":graph", intermediate = True, path = "obj/Generated.cs", tags = ["manual"])
    failure_test(name + "_no_intermediates", ":no_intermediates", "Intermediate exports require retain_intermediates")

    msbuild_graph_output(name = "unsafe_output", graph = ":graph", path = "../outside", tags = ["manual"])
    failure_test(name + "_output_escape", ":unsafe_output", "Graph output requires a safe")
    msbuild_graph_binary(name = "missing_project", graph = ":graph", project = "Missing.csproj", tags = ["manual"])
    failure_test(name + "_project", ":missing_project", "Select one generated project/framework")
    msbuild_graph(name = "multiple_frameworks", project_outputs = {
        "App.csproj|net9.0": ["bin/net9.0", "App.dll", "Exe"],
        "App.csproj|net10.0": ["bin/net10.0", "App.dll", "Exe"],
    }, **common)
    msbuild_graph_binary(name = "ambiguous_binary", graph = ":multiple_frameworks", project = "App.csproj", tags = ["manual"])
    failure_test(name + "_ambiguous_binary", ":ambiguous_binary", "Select one generated project/framework with project and framework: App.csproj")
    msbuild_graph_layout(name = "ambiguous_layout", graph = ":multiple_frameworks", project = "App.csproj", tags = ["manual"])
    failure_test(name + "_ambiguous_layout", ":ambiguous_layout", "Select one generated project/framework with project and framework: App.csproj")
    msbuild_graph_layout(name = "selected_layout", graph = ":multiple_frameworks", project = "App.csproj", framework = "net10.0", tags = ["manual"])
    analysis_test(name = name + "_selected_layout", target = ":selected_layout", impl = _selected_layout)
    msbuild_graph(name = "unsafe_project_output", project_outputs = {"App.csproj|net10.0": ["../bin", "App.dll", "Exe"]}, **common)
    msbuild_graph_binary(name = "unsafe_binary", graph = ":unsafe_project_output", project = "App.csproj", tags = ["manual"])
    failure_test(name + "_unsafe_binary", ":unsafe_binary", "Runtime outputs must be safe workspace-relative paths")
    msbuild_graph_layout(name = "unsafe_layout", graph = ":unsafe_project_output", project = "App.csproj", tags = ["manual"])
    failure_test(name + "_unsafe_layout", ":unsafe_layout", "Graph layout requires safe workspace-relative outputs")
    msbuild_graph_layout(name = "unsafe_combined_layout", graph = ":unsafe_project_output", projects = {"App.csproj|net10.0": "."}, tags = ["manual"])
    failure_test(name + "_unsafe_combined_layout", ":unsafe_combined_layout", "Graph layout requires safe workspace-relative outputs")
    for case, attrs, message in [
        ("coverage_executable", {"test_coverage": "coverlet"}, "test_coverage requires the mtp or vstest test protocol"),
        ("coverage_collector_protocol", {"test_protocol": "mtp", "test_coverage": "coverlet", "test_coverage_collector": {":package": "Runner.dll"}}, "test_coverage_collector requires VSTest Coverlet coverage"),
        ("coverage_collector_missing", {"test_protocol": "vstest", "test_coverage": "coverlet", "test_runner": {":package": "Runner.dll"}}, "VSTest Coverlet coverage requires test_coverage_collector"),
        ("exit_range", {"expected_exit_code": 256}, "expected_exit_code must be between"),
        ("exit_protocol", {"expected_exit_code": 100, "test_protocol": "mtp"}, "expected_exit_code requires"),
        ("settings", {"test_settings": "settings.xml", "test_settings_output": "generated.xml"}, "Declare either test_settings or test_settings_output"),
        ("test_directory", {"test_working_directory": "../outside"}, "test_working_directory must be a safe"),
        ("unsafe_test_outputs", {"test_protocol": "mtp", "test_output_dirs": ["../outside"]}, "test_output_dirs requires safe relative paths"),
        ("duplicate_test_outputs", {"test_protocol": "mtp", "test_output_dirs": ["logs", "logs"]}, "test_output_dirs requires distinct directories"),
        ("nested_test_outputs", {"test_protocol": "mtp", "test_output_dirs": ["logs/result", "logs"]}, "test_output_dirs cannot contain nested directories"),
        ("runner", {"test_protocol": "vstest", "test_runner": {":package": "../Runner.dll"}}, "test_runner path must be a safe relative path"),
        ("two_runners", {"test_protocol": "vstest", "test_runner": {":package": "Runner.dll", ":packages_core": "Runner.dll"}}, "test_runner accepts at most one package entry"),
        ("mtp_runner", {"test_protocol": "mtp", "test_runner": {":package": "Runner.dll"}}, "only supported by VSTest"),
        ("sharding", {"shard_count": 2}, "Executable tests do not yet support sharding"),
    ]:
        msbuild_graph_test(name = case, graph = ":graph", project = "App.csproj", tags = ["manual"], **attrs)
        failure_test(name + "_" + case, ":" + case, message)
