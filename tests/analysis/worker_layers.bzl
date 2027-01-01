"""Keep the actual worker package inputs disjoint across OCI layers."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")

_PACKAGES = {
    "managed": ["base-files", "libc-bin", "libgssapi-krb5-2", "libicu76", "libssl3t64", "libzstd1", "tzdata"],
    "test": ["bash", "coreutils", "findutils", "grep", "sed"],
    "archive": ["libxml2"],
    "native": ["binutils", "cmake", "libstdc++-14-dev", "ninja-build", "python-is-python3"],
    "source": ["curl", "git", "gpg", "gpgv", "libbrotli-dev", "pigz"],
    "debug": ["liblldb-22-dev"],
}

def _check(env, targets):
    seen = {}
    for tier in _PACKAGES:
        inputs = getattr(targets, tier)[DefaultInfo].files.to_list()
        for package in getattr(targets, tier + "_expected"):
            env.expect.that_collection(inputs).contains_at_least(package[DefaultInfo].files.to_list())
        for file in inputs:
            env.expect.that_bool(file in seen).equals(False)
            seen[file] = True
    for package in targets.separate:
        for file in package[DefaultInfo].files.to_list():
            env.expect.that_bool(file in seen).equals(False)

def _data(names, arch):
    return ["@debian_trixie//%s/%s:data" % (name, arch) for name in names]

def worker_layer_test(name, arch):
    """Check resolved package assignment without building an OCI image.

    Args:
        name: Name of the analysis test.
        arch: Debian architecture.
    """
    targets = {"separate": _data(["ca-certificates", "libarchive-tools"], arch)}
    for tier, packages in _PACKAGES.items():
        package = "//containers" if tier in ["managed", "test", "archive"] else "//msbuild/source_native/containers"
        targets[tier] = "%s:%s_packages_inputs" % (package, tier)
        targets[tier + "_expected"] = _data(packages, arch)
    analysis_test(
        name = name,
        targets = targets,
        impl = _check,
        config_settings = {"//command_line_option:platforms": str(Label("//containers:linux_" + arch))},
    )
