"""Project selection when ordinary Sync outputs are known only at execution."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildGraphInfo", "msbuild_graph", "msbuild_graph_binary", "msbuild_graph_layout", "msbuild_graph_output")

# buildifier: disable=bzl-visibility
load("//msbuild/private:group_metadata.bzl", "source_sets")

# buildifier: disable=bzl-visibility
load("//msbuild/private:providers.bzl", "DeferredProjectOutputsInfo", "MSBuildContractInfo")
load(":helpers.bzl", "action", "failure_test", "paths", "request")

def _contract_impl(ctx):
    # Sync requires root-package sources. Provide its ordinary contract here
    # so that the graph and its consumers run their production analysis.
    tc = ctx.toolchains["//msbuild:toolchain_type"]
    files = ctx.files.srcs
    return [
        DefaultInfo(files = depset([ctx.file.contract])),
        MSBuildContractInfo(
            projects = ["App.csproj"],
            srcs = depset(files),
            source_set = source_sets(files),
            configuration = "Release",
            framework = "",
            dotnet = tc.dotnet,
            sdk = tc.sdk,
            sdk_identity = tc.sdk_identity,
            sdk_version = tc.sdk_version,
            package_lock = None,
            managed_sdk = True,
            restore_sources_only = True,
            compile_placeholders = False,
        ),
    ]

_contract = rule(
    implementation = _contract_impl,
    attrs = {
        "contract": attr.label(default = ":contract.json", allow_single_file = True),
        "srcs": attr.label_list(default = [":App.csproj", ":Source.cs"], allow_files = True),
    },
    toolchains = ["//msbuild:toolchain_type"],
)

def _selection(env, targets):
    for target in [targets.raw, targets.grouped, targets.pack]:
        env.expect.that_bool(DeferredProjectOutputsInfo in target).equals(False)
    for target, consumer, mnemonic, framework in [
        (targets.build, targets.app, "MSBuildGraphRuntime", "net11.0"),
        (targets.publish, targets.layout, "MSBuildGraphLayout", ""),
    ]:
        env.expect.that_bool(DeferredProjectOutputsInfo in target).equals(True)
        graph = target[MSBuildGraphInfo]
        env.expect.that_collection(graph.projects.keys()).contains_exactly([])
        inputs = paths(action(consumer, mnemonic).inputs)
        env.expect.that_collection(inputs).contains_at_least([graph.contract.short_path, graph.directory.short_path])
        data = request(consumer, ".selection.json")
        env.expect.that_str(data["target"]).equals(graph.target)
        env.expect.that_str(data["selection"]["project"]).equals("App.csproj")
        env.expect.that_str(data["selection"]["framework"]).equals(framework)
        env.expect.that_bool(bool(data["selection"]["entry"])).equals(mnemonic == "MSBuildGraphRuntime")

def graph_project_selection_tests(name):
    """Register ordinary graph selection tests.

    Args:
        name: Analysis test prefix.
    """
    _contract(name = name + "_contract", tags = ["manual"])
    msbuild_graph(name = name + "_repeated", contract = ":" + name + "_contract", srcs = ["App.csproj", "Source.cs"], tags = ["manual"])
    failure_test(name + "_repeated_test", ":" + name + "_repeated", "Contract graph inherits srcs from Sync")
    targets = {"raw": ":graph", "grouped": ":publication_application"}
    for target in ["Build", "Publish", "Pack"]:
        label = name + "_" + target.lower()
        msbuild_graph(name = label, contract = ":" + name + "_contract", target = target, managed_sdk = False, tags = ["manual"])
        targets[target.lower()] = ":" + label
    msbuild_graph_binary(name = name + "_app", graph = targets["build"], project = "App.csproj", framework = "net11.0", tags = ["manual"])
    msbuild_graph_layout(name = name + "_layout", graph = targets["publish"], project = "App.csproj", tags = ["manual"])
    analysis_test(
        name = name,
        targets = targets | {"app": ":" + name + "_app", "layout": ":" + name + "_layout"},
        impl = _selection,
    )
    for case, consumer, attrs, message in [
        ("native_runfiles", msbuild_graph_binary, {"project": "App.csproj", "native_runfiles": True}, "native_runfiles requires a split Build graph"),
        ("output", msbuild_graph_output, {"project": "App.csproj"}, "Project artifact selection requires split_outputs"),
        ("projects", msbuild_graph_layout, {"projects": {"App.csproj|net11.0": "."}}, "Unknown configured graph layout project: App.csproj|net11.0"),
    ]:
        label = name + "_" + case
        consumer(name = label, graph = targets["build"], tags = ["manual"], **attrs)
        failure_test(label + "_test", ":" + label, message)
