"""Keep the worker package closures disjoint and sized for their workloads."""

load("@rules_testing//lib:unit_test.bzl", "unit_test")
load("@worker_packages//:packages.bzl", "LAYERS")

def _check(env):
    managed = LAYERS["managed"]
    native = LAYERS["native"]
    source = LAYERS["source"]
    debug = LAYERS["debug"]
    all_packages = managed + native + source + debug
    env.expect.that_int(len({name: True for name in all_packages})).equals(len(all_packages))
    env.expect.that_collection(all_packages).not_contains("libarchive-tools")
    env.expect.that_collection(managed).contains_at_least([
        "bash",
        "ca-certificates",
        "libgssapi-krb5-2",
        "libicu76",
        "libssl3t64",
        "tzdata",
    ])
    env.expect.that_collection(native).contains_at_least([
        "clang-22",
        "cmake",
        "coreutils",
        "ninja-build",
        "python3",
    ])
    env.expect.that_collection(source).contains_at_least([
        "curl",
        "git",
        "gpg",
        "gpgv",
        "libbrotli-dev",
        "pigz",
    ])
    env.expect.that_collection(debug).contains_at_least([
        "liblldb-22",
        "liblldb-22-dev",
        "libpython3.13",
        "lldb-22",
        "python3-lldb-22",
    ])

def worker_layer_test(name):
    """Check the resolved package assignment without building an OCI image."""
    unit_test(name = name, impl = _check)
