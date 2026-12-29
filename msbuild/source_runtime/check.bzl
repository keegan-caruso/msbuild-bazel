"""Validate the standalone runtime tar against the declared layout."""

load("//msbuild:defs.bzl", "msbuild_graph")
load("//msbuild:graph.bzl", "graph_test_rule")
load(":bootstrap.bzl", "producer_transition")

_package_test = graph_test_rule(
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
    constraints = [Label("@platforms//os:linux"), Label("@platforms//cpu:" + {"linux-arm64": "aarch64", "linux-x64": "x86_64"}[rid])]

    # data_paths takes single files. Compare to a compact inventory instead
    # of staging a second copy of the framework in every test run.
    native.genrule(
        name = name + "_inventory",
        srcs = [":layout"],
        outs = [name + ".inventory"],
        cmd = """
set -euo pipefail
export LC_ALL=C
(
  cd "$(execpath :layout)"
  test -z "$$(find -L . ! -type f ! -type d -print -quit)"
  find -L . -type f -printf '%m %P\\n' | sort
  find -L . -type f -print0 | sort -z | xargs -0 sha256sum
) > "$@"
""",
        exec_compatible_with = constraints,
        target_compatible_with = constraints,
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
