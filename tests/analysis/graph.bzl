"""Graph inputs, stable defaults, complete layouts and launch contracts."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:truth.bzl", "matching")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild:defs.bzl", "MSBuildLayoutInfo", "MSBuildProductInfo", "MSBuildRuntimeInfo", "MSBuildToolInfo", "msbuild_file_binding", "msbuild_graph", "msbuild_graph_binary", "msbuild_graph_layout", "msbuild_graph_layouts", "msbuild_graph_output", "msbuild_graph_restore", "msbuild_graph_runner", "msbuild_graph_test", "msbuild_layout", "msbuild_nuget_package", "msbuild_package_lock", "msbuild_runtime", "msbuild_runtime_layout", "msbuild_test_tool", "msbuild_tool")
load("//msbuild:toolchain.bzl", "msbuild_toolchain")

# buildifier: disable=bzl-visibility
load("//msbuild/private:defaults.bzl", "SyncProfileSettingInfo")

# buildifier: disable=bzl-visibility
load("//msbuild/private:sdk_bootstrap.bzl", "sdk_runner", "sdk_runtime")
load(":helpers.bzl", "action", "failure_test", "paths", "request")

_NativeToolsProbeInfo = provider("Whether native helper tools resolved in this configuration.", fields = ["enabled"])

def _native_tools_probe_impl(ctx):
    return [_NativeToolsProbeInfo(enabled = ctx.toolchains[Label("//msbuild:native_tools_type")] != None)]

_native_tools_probe = rule(
    implementation = _native_tools_probe_impl,
    toolchains = [config_common.toolchain_type(Label("//msbuild:native_tools_type"), mandatory = False)],
)

def _exec_probe_wrapper_impl(ctx):
    return [ctx.attr.dep[_NativeToolsProbeInfo]]

_exec_probe_wrapper = rule(
    implementation = _exec_probe_wrapper_impl,
    attrs = {"dep": attr.label(providers = [_NativeToolsProbeInfo], cfg = "exec", mandatory = True)},
)

def _generated_sdk_impl(ctx):
    root = ctx.label.name + "/"
    dotnet = ctx.actions.declare_file(root + "dotnet")
    ctx.actions.write(dotnet, "#!/bin/sh\n", is_executable = True)
    files = [dotnet]
    for relative in ["host/fxr/mock", "shared/Microsoft.NETCore.App/mock", "sdk/11.0.100/mock.targets"]:
        file = ctx.actions.declare_file(root + relative)
        ctx.actions.write(file, "")
        files.append(file)
    return [DefaultInfo(files = depset(files), executable = dotnet), OutputGroupInfo(dotnet = depset([dotnet]))]

_generated_sdk = rule(implementation = _generated_sdk_impl, executable = True)

def _sdk_runner_exec_alignment(env, target):
    bootstrap = action(target, "MSBuildRunnerBootstrap")
    env.expect.that_collection(paths(bootstrap.outputs)).contains("tests/analysis/generated_sdk_runner/ArtifactTools.dll")

def _sdk_host_runfiles_host(env, target):
    host = target[MSBuildRuntimeInfo]
    direct = getattr(host, "runfiles_host", None)
    env.expect.that_bool(direct != None).equals(True)
    env.expect.that_str(direct.dotnet.short_path).equals("tests/analysis/dotnet")
    env.expect.that_collection(paths(direct.files)).contains("tests/analysis/sdk.txt")

def _native_helpers_in_exec(env, target, expected):
    env.expect.that_bool(target[_NativeToolsProbeInfo].enabled).equals(expected)

def _adapter_flags(env, target):
    args = action(target, "MSBuildGraphBootstrap").argv
    if args[1] == "bootstrap":
        env.expect.that_str(args[-2]).equals("1")
        return
    command = " ".join(args)
    env.expect.that_str(command).contains("-p:RulesMSBuildCopyEngine=false")
    env.expect.that_str(command).contains("-p:UseAppHost=false")

def _adapter_defaults(env, target):
    args = action(target, "MSBuildGraphBootstrap").argv
    if args[1] == "bootstrap":
        env.expect.that_str(args[-2]).equals("0")
        return
    command = " ".join(args)
    env.expect.that_bool("RulesMSBuildCopyEngine" in command).equals(False)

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

def _sandbox_inputs_flag(env, target, expected_direct):
    build = action(target, "MSBuildGraph")
    is_direct = "sandbox-action" in build.argv
    env.expect.that_bool(is_direct).equals(expected_direct)

def _xmldoc_mode(env, targets):
    restore = action(targets.restore, "MSBuildGraphRestore")
    env.expect.that_str(restore.env.get("NUGET_XMLDOC_MODE", "")).equals("skip")

def _sync_profile(env, target):
    env.expect.that_bool(target[SyncProfileSettingInfo].enabled).equals(True)

def _processor_budget(env, target):
    inputs = paths(action(target, "MSBuildGraph").inputs)
    env.expect.that_collection(inputs).contains("tests/analysis/cpu_graph__app.contract.json")
    env.expect.that_collection(inputs).not_contains("tests/analysis/contract.json")
    settings = action(target, "MSBuildGraph").env
    env.expect.that_str(settings.get("DOTNET_PROCESSOR_COUNT", "")).equals("1")
    env.expect.that_bool("UNRELATED_ACTION_SETTING" in settings).equals(False)

def _unified_cache_restore_package_free(env, targets):
    restore = action(targets.restore, "MSBuildGraphRestore")
    env.expect.that_str(restore.env.get("RULES_MSBUILD_PARTITION_RESTORE", "")).equals("create")
    build = action(targets.app, "MSBuildGraph")
    env.expect.that_str(build.env.get("RULES_MSBUILD_PARTITION_RESTORE", "")).equals("apply")

def _independent_partition(env, targets):
    restore = paths(action(targets.restore, "MSBuildGraphRestore").inputs)
    build = paths(action(targets.app, "MSBuildGraph").inputs)
    env.expect.that_collection(restore).contains("tests/analysis/App.csproj")
    env.expect.that_collection(restore).not_contains("tests/analysis/Source.cs")
    env.expect.that_collection(build).contains("tests/analysis/Source.cs")
    dll = "tests/analysis/independent__app.graph/files/app/App.dll"
    env.expect.that_collection(paths(targets.project[DefaultInfo].files)).contains_exactly([dll])
    env.expect.that_collection(paths(action(targets.file, "Symlink").inputs)).contains_exactly([dll])
    env.expect.that_collection(paths(action(targets.directory, "MSBuildGraphOutput").inputs)).contains(dll)

def _locked_inputs(env, targets):
    prefix = "tests/analysis/locked_restore.restore/"
    restore = action(targets.restore, "MSBuildGraphRestore")
    env.expect.that_collection(paths(restore.inputs)).contains("tests/analysis/fixture.nupkg")
    env.expect.that_collection(paths(restore.inputs)).not_contains("tests/analysis/Source.cs")
    for target, expected in [(targets.app, ["app/obj", ".nuget/fixture/1.0.0"]), (targets.lib, ["lib/obj"])]:
        inputs = paths(action(target, "MSBuildGraph").inputs)
        env.expect.that_collection(inputs).not_contains("tests/analysis/fixture.nupkg")
        env.expect.that_collection([path.removeprefix(prefix) for path in inputs if path.startswith(prefix)]).contains_exactly(expected + ["managed-libraries"])

def _auto_stable_locked_inputs(env, target):
    build = action(target, "MSBuildGraph")
    env.expect.that_collection(paths(build.inputs)).contains_at_least(["tests/analysis/fixture.nupkg", "msbuild/graph-sandbox.sh"])
    env.expect.that_bool("RULES_MSBUILD_PARTITION_RESTORE" in build.env).equals(False)

def _stable_locked_inputs(env, targets):
    env.expect.that_collection(targets.restore[TestingAspectInfo].actions).contains_exactly([])
    build = action(targets.app, "MSBuildGraph")
    env.expect.that_collection(paths(build.inputs)).contains_at_least(["tests/analysis/fixture.nupkg", "msbuild/graph-sandbox.sh"])
    env.expect.that_bool("RULES_MSBUILD_PARTITION_RESTORE" in build.env).equals(False)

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

def _direct_runtime_runfiles(env, targets):
    app = targets.app[DefaultInfo]
    runfiles = paths(app.default_runfiles.files)
    env.expect.that_collection(runfiles).contains("tests/analysis/dotnet")
    env.expect.that_collection(runfiles).contains("tests/analysis/host/fxr/mock")
    env.expect.that_collection(runfiles).not_contains("tests/analysis/direct_host_layout.layout")
    env.expect.that_collection([a.mnemonic for a in targets.app[TestingAspectInfo].actions]).not_contains("MSBuildGraphRuntime")

def _launch(env, targets):
    host = targets.host[MSBuildRuntimeInfo]
    env.expect.that_collection(targets.app[DefaultInfo].default_runfiles.files.to_list()).contains_at_least(host.files.to_list())
    env.expect.that_collection(paths(targets.app[DefaultInfo].default_runfiles.files)).not_contains("tests/analysis/Runner.dll")

def _executable_launch(env, targets):
    host = targets.host[MSBuildRuntimeInfo]
    app = targets.app[DefaultInfo]
    runtime = action(targets.app, "MSBuildGraphRuntime").outputs.to_list()
    direct = getattr(host, "runfiles_host", None)
    expected_host = direct.files.to_list() if direct else host.files.to_list()

    # Exact membership rejects helper runtime/support files and launch requests.
    env.expect.that_collection(app.default_runfiles.files.to_list()).contains_exactly(runtime + expected_host + [app.files_to_run.executable])
    env.expect.that_collection(paths(app.default_runfiles.files)).not_contains("tests/analysis/Runner.dll")
    if not direct:
        env.expect.that_collection(paths(app.default_runfiles.files)).not_contains("tests/analysis/dotnet")

def _combined_layout(env, target):
    layout = action(target, "MSBuildGraphLayout")
    env.expect.that_collection(paths(layout.inputs)).contains("tests/analysis/graph.graph/workspace")
    env.expect.that_bool(request(target, ".layout.json")["output"].endswith("combined_export.layout")).equals(True)

def _selected_layout(env, target):
    layout = action(target, "MSBuildGraphLayout")
    env.expect.that_bool(any([arg.endswith("tests/analysis/multiple_frameworks.graph/workspace/bin/net10.0") for arg in layout.argv])).equals(True)

def _sdk_product(env, target):
    info = target[platform_common.ToolchainInfo].product
    env.expect.that_str(info.sdk_version).equals("11.0.100")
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
    data = request(target, ".runtime-layout.json")
    env.expect.that_str(data["provenance"]["baseSourceCommit"]).equals("core")
    env.expect.that_collection(paths(action(target, "MSBuildRuntimeLayout").inputs)).contains("tests/analysis/framework_layout.layout")

def _runtime_layout(env, target):
    layout = action(target, "MSBuildRuntimeLayout")
    env.expect.that_collection(paths(layout.inputs)).contains_at_least(["tests/analysis/framework_graph.graph/workspace", "tests/analysis/contract.json", "tests/analysis/dotnet"])
    data = request(target, ".runtime-layout.json")
    env.expect.that_str(data["managed"]["App.dll"]["path"]).equals("bin/Release/net10.0/App.dll")
    env.expect.that_str(data["native"]["dotnet"]["path"]).equals("dotnet")
    env.expect.that_str(data["shared"]).equals("shared/Microsoft.NETCore.App/10.0.0")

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

def _coverage(env, target):
    env.expect.that_collection(paths(target[InstrumentedFilesInfo].instrumented_files)).contains("tests/analysis/Source.cs")
    data = request(target, ".launch.json")
    env.expect.that_str(data["testOptions"]["coverage"]).equals("coverlet")
    env.expect.that_str(data["testOptions"]["coverageSources"]["tests/analysis/Source.cs"]).equals("tests/analysis/Source.cs")

def _external_coverage(env, target):
    env.expect.that_collection(paths(target[InstrumentedFilesInfo].instrumented_files)).contains_at_least([
        "tests/analysis/Library.cs",
        "tests/analysis/Source.cs",
    ])
    data = request(target, ".launch.json")
    env.expect.that_str(data["testOptions"]["coverageSources"]["Library.cs"]).equals("tests/analysis/Library.cs")
    env.expect.that_str(data["testOptions"]["coverageSources"]["Source.cs"]).equals("tests/analysis/Source.cs")

def graph_tests(name):
    """Declare graph analysis controls.

    Args:
        name: Test prefix.
    """
    _generated_sdk(name = "generated_sdk", tags = ["manual"])
    native.filegroup(name = "generated_sdk_dotnet", srcs = [":generated_sdk"], output_group = "dotnet", tags = ["manual"])
    sdk_runner(
        name = "generated_sdk_runner",
        dotnet = ":generated_sdk_dotnet",
        sdk = ":generated_sdk",
        sdk_version = "11.0.100",
        project = "App.csproj",
        sources = ":sdk_files",
        tags = ["manual"],
    )
    analysis_test(
        name = name + "_sdk_runner_exec_alignment",
        target = ":generated_sdk_runner",
        config_settings = {"//command_line_option:compilation_mode": "opt"},
        impl = _sdk_runner_exec_alignment,
    )
    sdk_runtime(
        name = "fake_sdk_host",
        dotnet = "dotnet",
        files = ":sdk_files",
        runtime_identifier = "linux-arm64",
        runtime_only = False,
        sdk_version = "11.0.100",
        tags = ["manual"],
        version = "11.0.0",
    )
    analysis_test(
        name = name + "_sdk_host_runfiles_host",
        target = ":fake_sdk_host",
        impl = _sdk_host_runfiles_host,
    )
    _native_tools_probe(name = "native_tools_probe", tags = ["manual"])
    _exec_probe_wrapper(name = "exec_native_tools_probe", dep = ":native_tools_probe", tags = ["manual"])
    analysis_test(
        name = name + "_native_helpers_enabled_in_exec",
        target = ":exec_native_tools_probe",
        config_settings = {str(Label("//msbuild:native_helpers")): True},
        impl = lambda env, target: _native_helpers_in_exec(env, target, True),
    )
    analysis_test(
        name = name + "_native_helpers_disabled_in_exec",
        target = ":exec_native_tools_probe",
        config_settings = {str(Label("//msbuild:native_helpers")): False},
        impl = lambda env, target: _native_helpers_in_exec(env, target, False),
    )
    msbuild_toolchain(name = "adapter_sdk", dotnet = "dotnet", runner = "Runner.dll", sdk = ":sdk_files", reuse_sdk_assemblies = True, tags = ["manual"])
    native.toolchain(name = "adapter_toolchain", toolchain = ":adapter_sdk", toolchain_type = "//msbuild:toolchain_type", tags = ["manual"])
    msbuild_graph_runner(name = "adapter_runner", tags = ["manual"])
    analysis_test(name = name + "_adapter_defaults", target = ":adapter_runner", impl = _adapter_defaults)
    analysis_test(name = name + "_adapter_reuse", target = ":adapter_runner", config_settings = {"//command_line_option:extra_toolchains": [str(Label(":adapter_toolchain"))]}, impl = _adapter_flags)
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
    msbuild_runtime(name = "source_host", layout = ":tool_layout", entry_point = "corerun", launch_mode = "corerun", tags = ["manual"])
    msbuild_graph_binary(name = "app", graph = ":graph", project = "App.csproj", runtime_host = ":source_host", tags = ["manual"])
    analysis_test(name = name + "_launch", targets = {"host": ":source_host", "app": ":app"}, impl = _launch)
    msbuild_layout(name = "smoke_host_layout", paths = {"dotnet": "dotnet"}, tags = ["manual"])
    msbuild_runtime(name = "smoke_host", layout = ":smoke_host_layout", entry_point = "dotnet", runtime_identifier = "linux-arm64", version = "11.0.0", data = ["payload.txt"], tags = ["manual"])
    msbuild_graph_test(name = "coverage_test", graph = ":graph", project = "App.csproj", test_protocol = "mtp", test_coverage = "coverlet", tags = ["manual"])
    analysis_test(name = name + "_coverage", target = ":coverage_test", impl = _coverage, config_settings = {"//command_line_option:collect_code_coverage": True})
    msbuild_layout(name = "direct_host_layout", paths = {"dotnet": "dotnet"}, tags = ["manual"])
    msbuild_runtime(
        name = "direct_host",
        layout = ":direct_host_layout",
        runfiles_entry = "dotnet",
        runfiles_files = [":sdk_files"],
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
        targets = {"app": ":direct_runfiles_app"},
        config_settings = {"//command_line_option:platforms": "@platforms//host"},
        impl = _direct_runtime_runfiles,
    )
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
    analysis_test(name = name + "_writable_launch", targets = {"host": ":smoke_host", "app": ":writable_smoke"}, impl = _executable_launch)
    msbuild_test_tool(name = "executable_test_tool", package = ":package", path = "Runner.dll", tags = ["manual"])
    for case, attrs, message in [
        ("sharding", {"shard_count": 2}, "Executable tests do not yet support sharding"),
        ("diagnostics", {"test_diagnostics": True}, "test_diagnostics currently requires VSTest"),
        ("runner", {"test_runner": ":executable_test_tool"}, "test_runner and test_adapters are only supported by VSTest"),
        ("adapters", {"test_adapters": [":executable_test_tool"]}, "test_runner and test_adapters are only supported by VSTest"),
    ]:
        msbuild_graph_test(name = "invalid_executable_" + case, **dict({"graph": ":graph", "project": "App.csproj", "runtime_host": ":smoke_host", "tags": ["manual"]}, **attrs))
        failure_test(name + "_executable_" + case, ":invalid_executable_" + case, message)
    msbuild_graph_layout(name = "export", graph = ":graph", project = "App.csproj", tags = ["manual"])
    msbuild_graph_layouts(name = "combined_export", graph = ":graph", projects = {"App.csproj|net10.0": "app"}, tags = ["manual"])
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
    ]:
        msbuild_runtime_layout(name = case, **dict(runtime_attrs, **attrs))
        failure_test(name + "_" + case, ":" + case, message)
    for case, attrs, message in [
        ("layout_empty", {"projects": {}}, "Graph layout batch requires at least one"),
        ("layout_missing", {"projects": {"Missing.csproj|net10.0": "."}}, "Unknown configured graph layout project"),
        ("layout_escape", {"projects": {"App.csproj|net10.0": "../outside"}}, "Graph layout destination must be a safe"),
    ]:
        msbuild_graph_layouts(name = case, graph = ":graph", tags = ["manual"], **attrs)
        failure_test(name + "_" + case, ":" + case, message)
    msbuild_graph_output(name = "file", graph = ":graph", path = "bin/Release/net10.0/App.dll", tags = ["manual"])
    msbuild_graph(
        name = "split",
        split_outputs = True,
        project_outputs = {"App.csproj|net10.0": ["bin", "App.dll", "Exe"]},
        project_artifacts = {"App.csproj|net10.0": ["obj/ref/App.dll", "bin/App.pdb"]},
        **common
    )
    analysis_test(name = name + "_split_outputs", target = ":split", impl = _split_outputs)
    msbuild_graph(
        name = "selected",
        split_outputs = True,
        project_outputs = {"App.csproj|net10.0": ["app", "App.dll", "Exe"], "Sibling.csproj|net10.0": ["sibling", "Sibling.dll", "Library"], "Lib.csproj|net10.0": ["lib", "Lib.dll", "Library"]},
        runtime_copies = {"app": ["lib/Lib.dll"]},
        project_artifacts = {"App.csproj|net10.0": ["obj/ref/App.dll", "app/App.pdb"]},
        **common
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
    msbuild_graph_layouts(name = "artifact_combined", projects = {"App.csproj|net10.0": "dest"}, **selected)
    msbuild_graph_binary(name = "artifact_app", project = "App.csproj", **selected)
    msbuild_graph_test(name = "artifact_test", project = "App.csproj", **selected)
    analysis_test(name = name + "_artifact_consumers", targets = {kind: ":artifact_" + kind for kind in ["reference", "implementation", "symbols", "file", "dll", "pdb", "copy", "directory", "app", "test", "layout", "combined", "framework"]}, impl = _artifact_consumers)
    for case, copies, message in [
        ("ref_copy", ["obj/ref/App.dll"], "Expected a declared implementation or symbol"),
        ("shadow_copy", ["app/App.dll"], "Conflicting runtime copy"),
    ]:
        msbuild_graph(
            name = case,
            split_outputs = True,
            project_outputs = {"App|net10.0": ["app", "App.dll", "Exe"]},
            project_artifacts = {"App|net10.0": ["obj/ref/App.dll", ""]},
            runtime_copies = {"app": copies},
            **common
        )
        failure_test(name + "_" + case, ":" + case, message)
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
    msbuild_toolchain(name = "osx_sdk", dotnet = "dotnet", runner = "Runner.dll", sdk = ":sdk_files", runtime_identifier = "osx-arm64", tags = ["manual"])
    native.toolchain(name = "osx_toolchain", toolchain = ":osx_sdk", toolchain_type = "//msbuild:toolchain_type", tags = ["manual"])
    msbuild_graph_runner(name = "osx_runner", tags = ["manual"])
    msbuild_graph(
        name = "auto_sandbox_graph",
        partitions = groups,
        share_restore = True,
        automatic_sandbox_inputs = True,
        linux_stable_paths = False,
        **dict(boundary, source_root = "", runner = ":osx_runner", split_outputs = False)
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
    msbuild_graph(
        name = "cpu_graph",
        partitions = groups,
        sandbox_inputs = True,
        linux_stable_paths = False,
        **dict(boundary, source_root = "", runner = ":adapter_runner", split_outputs = False)
    )
    analysis_test(
        name = name + "_processor_budget",
        target = ":cpu_graph__app",
        config_settings = {"//command_line_option:action_env": ["DOTNET_PROCESSOR_COUNT=1", "UNRELATED_ACTION_SETTING=ignore"]},
        impl = _processor_budget,
    )
    analysis_test(
        name = name + "_processor_budget_flag",
        target = ":cpu_graph__app",
        config_settings = {str(Label("//msbuild:dotnet_processor_count")): "1"},
        impl = _processor_budget,
    )
    msbuild_graph(
        name = "unified_restore_graph",
        partitions = groups,
        cache_restore = True,
        linux_stable_paths = False,
        **dict(boundary, source_root = "", split_outputs = False)
    )
    analysis_test(
        name = name + "_unified_cache_restore_package_free",
        targets = {"restore": ":unified_restore_graph_partition_restore", "app": ":unified_restore_graph__app"},
        impl = _unified_cache_restore_package_free,
    )
    msbuild_graph(
        name = "independent",
        partitions = groups,
        share_restore = True,
        linux_stable_paths = False,
        shared_srcs = [],
        project_compile_globs = {"App.csproj": ["Source*.cs"]},
        **dict(boundary, source_root = "", project_references = {"App.csproj": [], "Library.csproj": []}, project_inputs = {"App.csproj": ["App.csproj"], "Library.csproj": ["Library.csproj"]}, runtime_copies = {})
    )
    part = {"graph": ":independent__app", "tags": ["manual"]}
    msbuild_graph_output(name = "part_project", project = "App.csproj", **part)
    msbuild_graph_output(name = "part_file", path = "app/App.dll", **part)
    msbuild_graph_output(name = "part_directory", path = "app", directory = True, **part)
    msbuild_graph_output(name = "part_missing", path = "app/Other.dll", **part)
    failure_test(name + "_missing_partition_file", ":part_missing", "no workspace")
    analysis_test(
        name = name + "_independent_partition",
        targets = {"restore": ":independent__app__restore", "app": ":independent__app", "project": ":part_project", "file": ":part_file", "directory": ":part_directory"},
        impl = _independent_partition,
    )
    msbuild_graph(name = "grouped", partitions = groups, automatic_partitions = {"ignored": ["Missing.csproj"]}, **dict(boundary, split_outputs = False))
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
        **common
    )
    msbuild_graph(name = "locked", linux_stable_paths = False, **locked)
    msbuild_graph(name = "stable_locked", linux_stable_paths = True, automatic_restore = True, **locked)
    msbuild_graph(name = "auto_stable_locked", **dict(locked, cache_restore = False))
    native.platform(
        name = "qualified_linux_exec",
        constraint_values = ["@platforms//os:linux", "@platforms//cpu:aarch64", "//msbuild:qualified_linux_bwrap"],
    )
    analysis_test(
        name = name + "_auto_stable_locked_inputs",
        target = ":auto_stable_locked__app",
        config_settings = {"//command_line_option:extra_execution_platforms": [str(Label(":qualified_linux_exec"))]},
        impl = _auto_stable_locked_inputs,
    )
    analysis_test(name = name + "_stable_locked_inputs", targets = {"app": ":stable_locked__app", "restore": ":stable_locked_restore"}, impl = _stable_locked_inputs)
    analysis_test(name = name + "_locked_inputs", targets = {"app": ":locked__app", "lib": ":locked__lib", "restore": ":locked_restore"}, impl = _locked_inputs)
    analysis_test(
        name = name + "_nuget_xmldoc_mode_flag",
        targets = {"restore": ":locked_restore"},
        config_settings = {str(Label("//msbuild:nuget_xmldoc_mode")): "skip"},
        impl = _xmldoc_mode,
    )
    projects = ["App", "Left", "Right", "Leaf", "Spare"]
    msbuild_graph(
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
        **common
    )
    analysis_test(name = name + "_project_edges", targets = {"app": ":diamond__app", "contracts": ":diamond__contracts", "root": ":diamond__projects/App.csproj"}, impl = _project_edges)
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
    msbuild_graph(
        name = "deep",
        project_artifacts = {p + ".csproj|net10.0": ["" if p == "App" else p + "/ref/" + p + ".dll", ""] for p in deep_projects},
        **deep_common
    )
    msbuild_graph(
        name = "deep_no_ref",
        project_artifacts = {p + ".csproj|net10.0": ["" if p in ["App", "Leaf"] else p + "/ref/" + p + ".dll", ""] for p in deep_projects},
        **deep_common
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
    msbuild_graph(name = "automatic", partitions = "auto", **planned)
    msbuild_graph(name = "ordinary", **planned)
    msbuild_graph(name = "retained_auto", partitions = "auto", retain_intermediates = True, **planned)
    msbuild_graph(name = "unsupported_auto", partitions = "auto", **dict(planned, project_references = {}))
    msbuild_graph(name = "small", partitions = "auto", **dict(boundary, split_outputs = False))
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
        "SdkVersion": "11.0.100",
        "Properties": {"Configuration": "Release"},
        "SharedInputs": [],
        "DefinitionDigests": {"App.csproj": "0" * 64, "Library.csproj": "1" * 64},
        "Projects": {
            "App.csproj": {"Inputs": [], "OutputDirectories": [], "Configurations": [{"Properties": {"Configuration": "Release"}, "Inputs": ["App.csproj", "Source.cs"], "OutputDirectories": ["app"], "ReferenceBoundary": True}]},
            "Library.csproj": {"Inputs": [], "OutputDirectories": [], "Configurations": [{"Properties": {"Configuration": "Release"}, "Inputs": ["Library.csproj", "Library.cs"], "OutputDirectories": ["lib"], "ReferenceBoundary": True}]},
        },
        "PartitionReferences": {"App.csproj": ["Library.csproj"], "Library.csproj": []},
    })
    msbuild_graph(
        name = "starlark_part",
        partitions = groups,
        contract_json = starlark_contract,
        shared_srcs = [],
        managed_sdk = True,
        **dict(boundary, source_root = "", split_outputs = False)
    )
    msbuild_graph_test(name = "split_mtp", graph = ":selected", project = "App.csproj", test_protocol = "mtp", tags = ["manual"])
    analysis_test(
        name = name + "_starlark_contracts_and_split_mtp",
        targets = {"contracts": ":starlark_part__contracts", "app": ":starlark_part__app", "lib": ":starlark_part__lib", "mtp": ":split_mtp"},
        impl = _starlark_contracts,
    )
    msbuild_graph(
        name = "nested_partitions",
        partitions = groups,
        **dict(boundary, project_outputs = {"App.csproj|net10.0": ["app", "App.dll", "Exe"], "Library.csproj|net10.0": ["app/sub", "Library.dll", "Library"]}, runtime_copies = {})
    )
    failure_test(name + "_nested_partitions", ":nested_partitions", "Nested project output directories")
    for prefix, attributes in [("", boundary), ("impl_", dict(boundary, project_artifacts = {"Library.csproj|net10.0": ["", "lib/Library.pdb"]}))]:
        msbuild_graph(name = prefix + "producer", entry_projects = ["Library.csproj"], **attributes)
        msbuild_graph(name = prefix + "consumer", entry_projects = ["App.csproj"], external_projects = [":" + prefix + "producer"], **attributes)
    msbuild_graph_layout(name = "external_layout", project = "App.csproj", graph = ":consumer", tags = ["manual"])
    msbuild_graph_test(name = "external_coverage_test", graph = ":consumer", project = "App.csproj", test_protocol = "mtp", test_coverage = "coverlet", tags = ["manual"])
    analysis_test(name = name + "_external_coverage", target = ":external_coverage_test", impl = _external_coverage, config_settings = {"//command_line_option:collect_code_coverage": True})
    analysis_test(name = name + "_external", targets = {"producer": ":producer", "consumer": ":consumer", "layout": ":external_layout", "fallback": ":impl_consumer"}, impl = _external_projects)
    for case, entries, dependencies, message in [
        ("unknown_entry", ["Unknown.csproj"], [], "Unknown synchronized project"),
        ("external_entry", ["Library.csproj"], [":producer"], "Cannot use an external project as an entry"),
        ("no_selection", [], [":producer"], "External projects require entry_projects"),
        ("ambiguous_producer", ["App.csproj"], [":producer", ":impl_producer"], "Multiple producers"),
        ("invalid_external", ["App.csproj"], [":selected"], "same synchronized contract"),
    ]:
        msbuild_graph(name = case, entry_projects = entries, external_projects = dependencies, **boundary)
        failure_test(name + "_" + case, ":" + case, message)
    msbuild_graph_output(name = "absent_ref", project = "Sibling.csproj", artifact = "reference", **selected)
    failure_test(name + "_absent_ref", ":absent_ref", "Missing reference")
    msbuild_graph_output(name = "mixed_selection", path = "app/App.dll", project = "App.csproj", **selected)
    failure_test(name + "_mixed_selection", ":mixed_selection", "Project artifact selection requires")
    msbuild_graph(name = "nested_outputs", split_outputs = True, project_outputs = {"A|net10.0": ["bin", "A.dll", "Exe"], "B|net10.0": ["bin/b", "B.dll", "Library"]}, **common)
    failure_test(name + "_nested_outputs", ":nested_outputs", "Nested project output directories")
    msbuild_graph(name = "diagnostic", profile_build = True, retain_intermediates = True, **common)
    msbuild_graph_output(name = "intermediate", graph = ":diagnostic", intermediate = True, path = "obj/Generated.cs", tags = ["manual"])
    analysis_test(name = name + "_publication", targets = {"graph": ":graph", "file": ":file", "app": ":app", "diagnostic": ":diagnostic", "intermediate": ":intermediate"}, impl = _publication)
    msbuild_graph_output(name = "no_intermediates", graph = ":graph", intermediate = True, path = "obj/Generated.cs", tags = ["manual"])
    failure_test(name + "_no_intermediates", ":no_intermediates", "Intermediate exports require retain_intermediates")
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
    msbuild_graph_output(name = "restore_tree", graph = ":safe_restore", path = "obj", directory = True, tags = ["manual"])
    msbuild_graph_restore(name = "unsafe_restore", **common)
    failure_test(name + "_restore_paths", ":unsafe_restore", "Prepared Restore requires linux_stable_paths")
    msbuild_tool(name = "unsafe_tool", layout = ":tool_layout", entry_point = "../Tasks.dll", tags = ["manual"])
    failure_test(name + "_tool_escape", ":unsafe_tool", "Tool entry_point must be a safe")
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
    msbuild_graph_layouts(name = "unsafe_combined_layout", graph = ":unsafe_project_output", projects = {"App.csproj|net10.0": "."}, tags = ["manual"])
    failure_test(name + "_unsafe_combined_layout", ":unsafe_combined_layout", "Graph layout requires safe workspace-relative outputs")
    for case, attrs, message in [
        ("coverage_executable", {"test_coverage": "coverlet"}, "test_coverage requires the mtp or vstest test protocol"),
        ("coverage_collector_protocol", {"test_protocol": "mtp", "test_coverage": "coverlet", "test_coverage_collector": ":executable_test_tool"}, "test_coverage_collector requires VSTest Coverlet coverage"),
        ("coverage_collector_missing", {"test_protocol": "vstest", "test_coverage": "coverlet", "test_runner": ":executable_test_tool"}, "VSTest Coverlet coverage requires test_coverage_collector"),
        ("exit_range", {"expected_exit_code": 256}, "expected_exit_code must be between"),
        ("exit_protocol", {"expected_exit_code": 100, "test_protocol": "mtp"}, "expected_exit_code requires"),
        ("settings", {"test_settings": "settings.xml", "test_settings_output": "generated.xml"}, "Declare either test_settings or test_settings_output"),
        ("test_directory", {"test_working_directory": "../outside"}, "test_working_directory must be a safe"),
        ("runner", {"test_protocol": "vstest"}, "VSTest requires an explicit test_runner"),
        ("two_runners", {"test_protocol": "vstest", "test_runner": ":executable_test_tool", "test_sdk_runner": True}, "VSTest requires an explicit test_runner"),
        ("mtp_runner", {"test_protocol": "mtp", "test_sdk_runner": True}, "only supported by VSTest"),
        ("sharding", {"shard_count": 2}, "Executable tests do not yet support sharding"),
    ]:
        msbuild_graph_test(name = case, graph = ":graph", project = "App.csproj", tags = ["manual"], **attrs)
        failure_test(name + "_" + case, ":" + case, message)
