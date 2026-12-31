"""Select Linux ARM64 image inputs independent of the Bazel host platform."""

load("@bazel_tools//tools/build_defs/repo:http.bzl", "http_archive", "http_file")

# Include only the runtime libraries needed by managed workers. Dependencies
# of explicitly requested APT packages are added from the lock below.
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

def _deb_repo(name):
    # Debian package names can contain '+' but Bazel repository names cannot.
    return "deb_" + name.replace("+", "_")

def _packages(ctx):
    ctx.file("BUILD.bazel", "\n".join([
        'alias(name = "{0}", actual = "@{1}//:data", visibility = ["//visibility:public"])'.format(name, _deb_repo(name))
        for name in ctx.attr.packages
    ]))
    ctx.file("packages.bzl", "LAYERS = %s\n" % repr(ctx.attr.layers))

_packages_repo = repository_rule(
    implementation = _packages,
    attrs = {
        "layers": attr.string_list_dict(),
        "packages": attr.string_list(),
    },
)

def _closure(dependencies, roots):
    result = {name: True for name in roots}
    for name in roots:
        for dep in dependencies[name]:
            result[dep] = True
    return result

def _images(ctx):
    lock = json.decode(ctx.read(Label("//containers:debian-trixie.lock.json")))
    if lock["version"] != 2:
        fail("Expected a rules_distroless v2 package lock")
    packages = lock["packages"]
    dependencies = {p["name"]: [] for p in packages.values()}
    if len(dependencies) != len(packages):
        fail("Expected one entry per Debian package")

    # Expand only install roots. Transitive libraries selected individually
    # for leaner layers must not pull entire dependency trees into them.
    roots = lock["dependency_sets"]["debian_trixie"]["sets"]["arm64"]
    for key, version in roots.items():
        package = packages[key + "=" + version]
        dependencies[package["name"]] = [packages[dep]["name"] for dep in package["depends_on"]]

    # CMake and bsdtar share libarchive. Keep its libraries in a separate
    # layer so managed dev guests can reuse them without installing Clang.
    archive = _closure(dependencies, ["libarchive-tools"])
    archive.pop("libarchive-tools")
    layers = {}
    assigned = {}
    for tier, closure in [
        ("managed", _closure(dependencies, _MANAGED)),
        ("test", _closure(dependencies, _TEST)),
        ("archive", archive),
        ("native", _closure(dependencies, _NATIVE)),
        ("source", _closure(dependencies, _SOURCE)),
        ("debug", _closure(dependencies, ["liblldb-22-dev"])),
    ]:
        layers[tier] = sorted([p for p in closure if p not in assigned])
        assigned.update(closure)

    # Use the signed resolution recorded at refresh time. Image builds
    # fetch only the selected archives and never consult live APT indices.
    for package in packages.values():
        name = package["name"]
        if package["architecture"] not in ("arm64", "all") or not package["sha256"]:
            fail("Expected a locked ARM64 Debian package for " + name)
        http_archive(
            name = _deb_repo(name),
            build_file_content = 'filegroup(name = "data", srcs = glob(["data.tar*"]), visibility = ["//visibility:public"])',
            sha256 = package["sha256"],
            type = "deb",
            urls = package["urls"],
        )
    _packages_repo(name = "worker_packages", layers = layers, packages = dependencies.keys())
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
