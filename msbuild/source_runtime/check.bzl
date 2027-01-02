"""Validate the standalone runtime tar against the declared layout."""

load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph")
load("@rules_msbuild//msbuild:extension_api.bzl", "SDK_PLATFORMS")
load("@rules_msbuild//msbuild:graph.bzl", "graph_test_rule")
load(":bootstrap.bzl", "producer_transition")
load(":package.bzl", "runtime_inventory")

_package_test = graph_test_rule(
    custom_host = True,
    extra_attrs = {
        "bootstrap": attr.string(mandatory = True),
        "_allowlist_function_transition": attr.label(default = Label("@bazel_tools//tools/allowlists/function_transition_allowlist")),
    },
    cfg = producer_transition,
)

def runtime_package_check(name, bootstrap, version, rid, commit, managed_count):
    """Test archive safety, membership and equality with the Bazel layout.

    Args:
        name: Test label in the product repository.
        bootstrap: Canonical producer SDK registration label.
        version: Expected framework version.
        rid: Linux runtime identifier.
        commit: Source revision stamped into the product.
        managed_count: Expected number of managed assemblies.
    """
    constraints = SDK_PLATFORMS[rid]

    # data_paths takes single files. Compare to a compact inventory instead
    # of staging a second copy of the framework in every test run.
    runtime_inventory(
        name = name + "_inventory",
        constraints = constraints,
        controller = ":controller",
        out = name + ".inventory",
    )
    msbuild_graph(
        name = name + "_build",
        contract = native.package_relative_label(":check-contract.json"),
        srcs = [],
        input_paths = {Label(":check/" + file): file for file in ["Check.csproj", "Program.cs"]},
        project_outputs = {"Check.csproj|net11.0": ["bin/Release/net11.0", "Check.dll", "Exe"]},
        target_compatible_with = constraints,
    )
    _package_test(
        bootstrap = bootstrap,
        runtime_host = Label(bootstrap).same_package_label("sdk_runtime"),
        name = name,
        graph = ":" + name + "_build",
        project = "Check.csproj",
        args = [version, rid, commit, str(managed_count)],
        data_paths = {
            ":runtime_package": "runtime.tar.gz",
            ":" + name + "_inventory": "layout.inventory",
        },
        native_runfiles = False,
        target_compatible_with = constraints,
        visibility = ["//visibility:public"],
    )
