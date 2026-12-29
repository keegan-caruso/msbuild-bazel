"""Ubuntu 26.04 ARM64 compiler and SDK prerequisites for the sealed VMR."""

_ARCHIVE = "https://archive.ubuntu.com/ubuntu/pool/"
_SNAPSHOT = "https://snapshot.ubuntu.com/ubuntu/20261115T000000Z/pool/"

# The SDK overlay records binary package identities. Several of those
# binaries are published under a different source package in the pool.
_OVERLAY = {
    "cpio": "main/c/cpio",
    "file": "main/f/file",
    "gettext": "main/g/gettext",
    "gettext-base": "main/g/gettext",
    "libbrotli-dev": "main/b/brotli",
    "liblldb-18": "universe/l/llvm-toolchain-18",
    "liblldb-18-dev": "universe/l/llvm-toolchain-18",
    "libmagic-mgc": "main/f/file",
    "libmagic1t64": "main/f/file",
    "libncurses6": "main/n/ncurses",
    "libpython3.14": "main/p/python3.14",
    "lldb-18": "universe/l/llvm-toolchain-18",
    "locales": "main/g/glibc",
    "pigz": "universe/p/pigz",
    "python-is-python3": "main/w/what-is-python",
    "python3-lldb-18": "universe/l/llvm-toolchain-18",
    "time": "main/t/time",
}

# Additional VM base dependencies from signed resolute-updates/main
# Packages at the same snapshot as the runtime catalog.
_BASE = {
    "main/c/ca-certificates/ca-certificates_20260816ubuntu0.26.04.2_all.deb": "a7e3bf769aec16ba21ca39cba180d6d311dafcbae68346a05f137c5cc26c9ca6",
    "main/c/curl/curl_8.18.0-1ubuntu2.8_arm64.deb": "c36ec0de66d79adc9f8748d54cd0b2ac6b3d3458e0145dd83c9524345fb9e562",
    "main/o/openssl/openssl_3.5.5-1ubuntu3.7_arm64.deb": "623ea7ec0eb80da3f40e89e3318a4e82d4c64146d206c90cabbce6998d822fa8",
}

def _native(ctx):
    catalog = json.decode(ctx.read(ctx.attr._runtime))
    if catalog["platform"] != "linux-arm64" or catalog["distribution"] != "ubuntu-26.04":
        fail("Expected Ubuntu 26.04 ARM64 package catalog")
    files = dict(_BASE)
    for item in catalog["packages"]:
        if not item["url"].startswith(_ARCHIVE):
            fail("Unexpected native package origin: " + item["url"])
        files[item["url"][len(_ARCHIVE):]] = item["sha256"]
    for item in json.decode(ctx.read(ctx.attr._overlay))["packages"]:
        name = item["name"]
        version = item["version"].split(":")[-1]
        files["%s/%s_%s_%s.deb" % (_OVERLAY[name], name, version, item["architecture"])] = item["sha256"]

    download_packages(ctx, files, "arm64", ctx.attr.controller, sdk = True)
    return ctx.repo_metadata(reproducible = True)

def download_packages(ctx, files, architecture, controller, sdk = False):
    """Fetch a verified Ubuntu package set and expose archive and bwrap.

    Args:
        ctx: Repository context.
        files: Ubuntu pool paths mapped to SHA-256 digests.
        architecture: arm64 or x64.
        controller: Label of the independent downloaded SDK provider.
        sdk: Include the extra account and TLS setup for VMR builds.
    """
    packages = {}
    suffix = {"arm64": "_arm64.deb", "x64": "_amd64.deb"}[architecture]
    ctx.report_progress("Fetching %d Ubuntu packages for the .NET %s build" % (len(files), "SDK" if sdk else "runtime"))
    downloads = []
    for path, digest in files.items():
        if not digest:
            fail("Native package requires a SHA-256 pin: " + path)
        target = path.split("/")[-1].split("_")[0] + ".deb"
        if target in packages or not (path.endswith(suffix) or path.endswith("_all.deb")):
            fail("Duplicate or incompatible native package: " + path)
        packages[target] = digest
        downloads.append(ctx.download(
            url = [_ARCHIVE + path, _SNAPSHOT + path],
            output = target,
            sha256 = digest,
            block = False,
        ))
    for download in downloads:
        download.wait()
    ctx.file("BUILD.bazel", """load(%s, "assemble")
assemble(name = "archive", packages = %s, architecture = %s, controller = %s, sdk = %s)
""" % (json.encode(str(Label("//msbuild/source_native:assembly.bzl"))), json.encode(packages), json.encode(architecture), json.encode(controller), sdk))

native_repositories = repository_rule(
    implementation = _native,
    attrs = {
        "controller": attr.string(mandatory = True),
        "_runtime": attr.label(default = Label("//:tests/runtime/native-packages.json")),
        "_overlay": attr.label(default = Label("//:tests/source_sdk/native_overlay/packages.json")),
    },
)
