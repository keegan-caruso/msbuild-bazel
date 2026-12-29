"""SDK identity controls across Sync, Restore, external and direct builds."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "msbuild_graph")
load("//msbuild:graph.bzl", "MSBuildGraphInfo", "MSBuildGraphRestoreInfo")
load("//msbuild:groups.bzl", "ProjectGroupContractInfo", "ProjectGroupContractsInfo", "msbuild_group_contract")
load("//msbuild/testing:defs.bzl", "RunnerSdkInfo")
load(":helpers.bzl", "action", "failure_test")

def _payload(ctx):
    return {"sdk": ctx.attr.payload[DefaultInfo].files, "sdk_identity": {file: True for file in ctx.files.payload}}

def _sync_view_impl(ctx):
    original = ctx.attr.original[ProjectGroupContractInfo]
    contract = ctx.attr.original[DefaultInfo].files.to_list()[0]
    return [DefaultInfo(files = depset([contract])), ProjectGroupContractsInfo(
        label = ctx.label,
        group = original.group,
        contracts = {original.group.label: contract},
        plans = {original.group.label: original.group.plan},
        selection_errors = {original.group.label: original.selection_error} if original.selection_error else {},
        configuration = original.configuration,
        framework = original.framework,
        dotnet = original.dotnet,
        sdk_version = original.sdk_version,
        package_lock = original.package_lock,
        restore_sources_only = original.restore_sources_only,
        compile_placeholders = original.compile_placeholders,
        **_payload(ctx),
    )]

_sync_view = rule(implementation = _sync_view_impl, attrs = {
    "original": attr.label(providers = [ProjectGroupContractInfo], default = ":product_leaf_contract"),
    "payload": attr.label(mandatory = True, cfg = "exec"),
})

def _graph_view_impl(ctx):
    graph = ctx.attr.original[MSBuildGraphInfo]
    return [ctx.attr.original[DefaultInfo], MSBuildGraphInfo(
        target = graph.target,
        directory = graph.directory,
        boundary = graph.boundary,
        artifacts = graph.artifacts,
        intermediates = graph.intermediates,
        contract = graph.contract,
        dotnet = graph.dotnet,
        projects = graph.projects,
        coverage_sources = graph.coverage_sources,
        **_payload(ctx),
    )]

_graph_view = rule(implementation = _graph_view_impl, attrs = {
    "original": attr.label(providers = [MSBuildGraphInfo], default = ":product_leaf"),
    "payload": attr.label(mandatory = True, cfg = "exec"),
})

def _restore_view_impl(ctx):
    restore = ctx.attr.original[MSBuildGraphRestoreInfo]
    return [ctx.attr.original[DefaultInfo], MSBuildGraphRestoreInfo(
        directory = restore.directory,
        contract = restore.contract,
        runner = restore.runner,
        scope = getattr(restore, "scope", None),
        **_payload(ctx),
    )]

_restore_view = rule(implementation = _restore_view_impl, attrs = {
    "original": attr.label(providers = [MSBuildGraphRestoreInfo], default = ":safe_restore"),
    "payload": attr.label(mandatory = True, cfg = "exec"),
})

def _runner_view_impl(ctx):
    return [DefaultInfo(files = ctx.attr.original[DefaultInfo].files), RunnerSdkInfo(dotnet = ctx.toolchains["//msbuild:toolchain_type"].dotnet, **_payload(ctx))]

_runner_view = rule(implementation = _runner_view_impl, attrs = {
    "original": attr.label(default = ":runner_payload"),
    "payload": attr.label(mandatory = True, cfg = "exec"),
}, toolchains = ["//msbuild:toolchain_type"])

def _accepted(env, target):
    env.expect.that_bool(len(action(target, "MSBuildGraph").outputs.to_list()) > 0).equals(True)

def _direct(env, target):
    build = action(target, "MSBuildGraph")
    env.expect.that_collection(build.argv).contains("sandbox-action")

def sdk_identity_tests(name):
    """Register matching and differing artifact-set controls.

    Args:
        name: Fixture and test target prefix.
    """
    native.filegroup(name = name + "_reordered", srcs = ["shared/Microsoft.NETCore.App/mock", "shared/Microsoft.AspNetCore.App/mock", "sdk.txt", "host/fxr/mock", "dotnet"], tags = ["manual"])

    # Keep version, host and file count fixed while replacing one payload file.
    native.filegroup(name = name + "_different", srcs = ["dotnet", "host/fxr/mock", "sdk-extra.txt", "shared/Microsoft.AspNetCore.App/mock", "shared/Microsoft.NETCore.App/mock"], tags = ["manual"])
    for variant in ["reordered", "different"]:
        payload = ":" + name + "_" + variant
        prefix = name + "_" + variant
        _sync_view(name = prefix + "_sync", payload = payload, tags = ["manual"])
        msbuild_group_contract(name = prefix + "_contract", sync = ":" + prefix + "_sync", group = ":product_leaf_contract", tags = ["manual"])
        _graph_view(name = prefix + "_external", payload = payload, tags = ["manual"])
        _restore_view(name = prefix + "_restore", payload = payload, tags = ["manual"])
        _runner_view(name = prefix + "_runner", payload = payload, tags = ["manual"])
        common = {"runner": ":runner_payload", "split_outputs": True, "tags": ["manual"]}
        msbuild_graph(name = prefix + "_group", contract = ":" + prefix + "_contract", **common)
        msbuild_graph(name = prefix + "_group_external", contract = ":product_left_contract", external_projects = [":" + prefix + "_external"], **common)
        msbuild_graph(name = prefix + "_prepared", contract = "contract.json", srcs = ["App.csproj", "Source.cs"], restore = ":" + prefix + "_restore", linux_stable_paths = True, **dict(common, split_outputs = False))
        msbuild_graph(name = prefix + "_direct", contract = ":product_leaf_contract", runner = ":" + prefix + "_runner", sandbox_inputs = True, linux_stable_paths = False, split_outputs = True, tags = ["manual"])
        msbuild_graph(name = prefix + "_cached", contract = ":product_leaf_contract", runner = ":" + prefix + "_runner", cache_restore = True, linux_stable_paths = False, split_outputs = True, tags = ["manual"])
        msbuild_graph(
            name = prefix + "_ordinary_external",
            contract = "contract.json",
            srcs = ["App.csproj"],
            entry_projects = ["Consumer/Consumer.csproj"],
            project_references = {"Consumer/Consumer.csproj": ["Leaf/Leaf.csproj"], "Leaf/Leaf.csproj": []},
            project_inputs = {"Consumer/Consumer.csproj": [], "Leaf/Leaf.csproj": []},
            external_projects = [":" + prefix + "_external"],
            project_outputs = {"Consumer/Consumer.csproj|net11.0": ["consumer", "Consumer.dll", "Library"], "Leaf/Leaf.csproj|net11.0": ["Leaf/bin/Release/net11.0", "Leaf.dll", "Library"]},
            project_artifacts = {"Consumer/Consumer.csproj|net11.0": ["consumer/ref/Consumer.dll", "consumer/Consumer.pdb"], "Leaf/Leaf.csproj|net11.0": ["Leaf/obj/Release/net11.0/ref/Leaf.dll", "Leaf/bin/Release/net11.0/Leaf.pdb"]},
            **common,
        )
        for case, message in [
            ("group", "Group Build and Restore require the SDK selected by Sync"),
            ("group_external", "External group Build must use the consumer SDK"),
            ("ordinary_external", "External projects must use the same synchronized contract and SDK"),
            ("prepared", "Prepared Restore must use the graph's contract, runner and SDK"),
            ("direct", "sandbox_inputs requires an ordinary local partitioned Build with split outputs and the matching SDK"),
            ("cached", "Cached group Restore requires a graph runner built with the Sync SDK"),
        ]:
            target = ":" + prefix + "_" + case
            if variant == "different":
                failure_test(target[1:] + "_test", target, message)
            else:
                analysis_test(name = target[1:] + "_test", target = target, impl = _direct if case == "direct" else _accepted)
