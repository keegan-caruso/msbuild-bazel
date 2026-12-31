"""SDK identity controls across Sync, Restore, external and direct builds."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildGraphInfo")
load("//msbuild:graph.bzl", "msbuild_graph_generated")
load("//msbuild:groups.bzl", "ProjectGroupContractsInfo")
load("//msbuild/testing:defs.bzl", "msbuild_graph")
load("//msbuild/testing:internal.bzl", "MSBuildGraphRestoreInfo", "RunnerSdkInfo")
load(":graph_publication.bzl", "ordinary_consumer")
load(":helpers.bzl", "action", "failure_test")

def _payload(ctx):
    return {"sdk": ctx.attr.payload[DefaultInfo].files, "sdk_identity": {file: True for file in ctx.files.payload}}

def _view_impl(ctx):
    original = ctx.attr.original
    files = original[DefaultInfo]
    overrides = _payload(ctx)
    if ProjectGroupContractsInfo in original:
        provider_type = ProjectGroupContractsInfo
        overrides["label"] = ctx.label
        files = DefaultInfo(files = depset([files.files.to_list()[0]]))
    elif MSBuildGraphRestoreInfo in original:
        provider_type = MSBuildGraphRestoreInfo
    else:
        provider_type = MSBuildGraphInfo
    source = original[provider_type]
    fields = {key: getattr(source, key) for key in dir(source) if key not in ["to_json", "to_proto"]}
    return [files, provider_type(**(fields | overrides))]

_view = rule(implementation = _view_impl, attrs = {
    "original": attr.label(mandatory = True, providers = [[ProjectGroupContractsInfo], [MSBuildGraphInfo], [MSBuildGraphRestoreInfo]]),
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
        for kind, original in [("sync", ":product_leaf_contract"), ("external", ":product_leaf"), ("restore", ":safe_restore")]:
            _view(name = prefix + "_" + kind, original = original, payload = payload, tags = ["manual"])
        _runner_view(name = prefix + "_runner", payload = payload, tags = ["manual"])
        common = {"runner": ":runner_payload", "split_outputs": True, "tags": ["manual"]}
        msbuild_graph(name = prefix + "_group", contract = ":" + prefix + "_sync", group = ":product_leaf_contract", **common)
        msbuild_graph(name = prefix + "_group_external", contract = ":product_left_contract", external_projects = [":" + prefix + "_external"], **common)
        msbuild_graph_generated(name = prefix + "_prepared", contract = "contract.json", srcs = ["App.csproj", "Source.cs"], restore = ":" + prefix + "_restore", **dict(common, split_outputs = False))
        msbuild_graph(name = prefix + "_direct", contract = ":product_leaf_contract", runner = ":" + prefix + "_runner", cache_restore = False, sandbox_inputs = True, split_outputs = True, tags = ["manual"])
        msbuild_graph(name = prefix + "_cached", contract = ":product_leaf_contract", runner = ":" + prefix + "_runner", cache_restore = True, split_outputs = True, tags = ["manual"])
        ordinary_consumer(prefix + "_ordinary_external", ":" + prefix + "_external")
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
