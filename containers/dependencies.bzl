"""Select Linux ARM64 image inputs independent of the Bazel host platform."""

load("@bazel_tools//tools/build_defs/repo:http.bzl", "http_file")

# The lock records a transitive closure only for manifest roots. Name
# runtime libraries explicitly, including Kerberos's private dependencies.
_MANAGED = [
    "base-files",  # Debian identification and merged /usr symlinks.
    "libc-bin",  # Provides the C.UTF-8 locale for every worker.
    "libcom-err2",
    "libgssapi-krb5-2",
    "libicu76",
    "libk5crypto3",
    "libkeyutils1",
    "libkrb5-3",
    "libkrb5support0",
    "libssl3t64",
    "libstdc++6",
    "libzstd1",
    "tzdata",
    "zlib1g",
]

# Bazel's test-setup.sh runs under Bash and manipulates runfiles and reports.
_TEST = [
    "bash",
    "coreutils",
    "findutils",
    "grep",
    "sed",
]

_NATIVE = [
    "clang-22",
    "cmake",
    "diffutils",
    "gzip",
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

    # CMake and bsdtar share libarchive. Keep its libraries in a separate
    # layer so managed dev guests can reuse them without installing Clang.
    archive = _closure(packages, ["libarchive-tools"])
    archive.pop("libarchive-tools")
    layers = {}
    assigned = {}
    for tier, closure in [
        ("managed", _closure(packages, _MANAGED)),
        ("test", _closure(packages, _TEST)),
        ("archive", archive),
        ("native", _closure(packages, _NATIVE)),
        ("source", _closure(packages, _SOURCE)),
        ("debug", _closure(packages, ["liblldb-22-dev"])),
    ]:
        layers[tier] = sorted([p for p in closure if p not in assigned])
        assigned.update(closure)
    _packages_repo(name = "worker_packages", layers = layers)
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
