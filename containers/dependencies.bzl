"""Select Linux ARM64 image inputs independent of the Bazel host platform."""

load("@bazel_tools//tools/build_defs/repo:http.bzl", "http_file")

# The lock records a transitive closure only for manifest roots. Name
# runtime libraries explicitly, including Kerberos's private dependencies.
_MANAGED = [
    "bash",
    "ca-certificates",
    "libcom-err2",
    "libgssapi-krb5-2",
    "libicu76",
    "libk5crypto3",
    "libkeyutils1",
    "libkrb5-3",
    "libkrb5support0",
    "libssl3t64",
    "libstdc++6",
    "tzdata",
    "zlib1g",
]

_NATIVE = [
    "clang-22",
    "cmake",
    "coreutils",
    "diffutils",
    "findutils",
    "grep",
    "gzip",
    "libc-bin",
    "libclang-rt-22-dev",
    "libicu-dev",
    "libkrb5-dev",
    "liblttng-ust-dev",
    "libnuma-dev",
    "libssl-dev",
    "libunwind-dev",
    "lld-22",
    "llvm-22",
    "ninja-build",
    "pkgconf",
    # CoreCLR checks for Python and runs generators during compilation.
    "python-is-python3",
    "sed",
    "tar",
    "xz-utils",
    "zlib1g-dev",
]

_SOURCE = [
    "curl",
    "git",
    "gpg",
    "gpgv",
    "libbrotli-dev",
    "pigz",
]

def _packages(ctx):
    ctx.file("BUILD.bazel", "")
    ctx.file("packages.bzl", "LAYERS = %s\n" % repr(ctx.attr.layers))

_packages_repo = repository_rule(
    implementation = _packages,
    attrs = {"layers": attr.string_list_dict()},
)

def _closure(packages, roots):
    result = {name: True for name in roots}
    for name in roots:
        for dep in packages[name]["dependencies"]:
            result[dep["name"]] = True
    return result

def _images(ctx):
    lock = json.decode(ctx.read(Label("//containers:debian-trixie.lock.json")))
    packages = {p["name"]: p for p in lock["packages"]}
    managed = _closure(packages, _MANAGED)
    native = managed | _closure(packages, _NATIVE)
    source = native | _closure(packages, _SOURCE)
    debug = _closure(packages, ["liblldb-22-dev"])
    _packages_repo(
        name = "worker_packages",
        layers = {
            "managed": sorted(managed),
            "native": sorted([p for p in native if p not in managed]),
            "source": sorted([p for p in source if p not in native]),
            "debug": sorted([p for p in debug if p not in source]),
        },
    )
    pin = json.decode(ctx.read(Label("//:scripts/toolchains.json")))["bazelisk"]["platforms"]["linux-arm64"]
    http_file(
        name = "container_bazelisk",
        downloaded_file_path = "bazelisk",
        executable = True,
        sha256 = pin["sha256"],
        urls = [pin["url"]],
    )
    return ctx.extension_metadata(reproducible = True)

images = module_extension(implementation = _images)
