"""Debian filesystem overlays for the graph, test, native and debugger layers."""

load("@repo_toolchain_pins//:pins.bzl", "LLVM_VERSION")
load("@rules_distroless//distroless:defs.bzl", "cacerts")
load("@rules_pkg//pkg:mappings.bzl", "pkg_attributes", "pkg_files", "strip_prefix")
load("@rules_pkg//pkg:tar.bzl", "pkg_tar")

# Container helpers share the repository's pinned source-tool bootstrap.
# buildifier: disable=bzl-visibility
load("//msbuild/private:source_tools.bzl", "controller_action")

def _glibc_overlay_impl(ctx):
    output = ctx.actions.declare_file(ctx.label.name + ".tar")
    controller_action(
        ctx,
        arguments = ["glibc-overlay", ctx.file.src.path, output.path],
        inputs = [ctx.file.src],
        outputs = [output],
        mnemonic = "GlibcOverlay",
    )
    return [DefaultInfo(files = depset([output]))]

_glibc_overlay = rule(
    implementation = _glibc_overlay_impl,
    attrs = {
        "src": attr.label(allow_single_file = True, mandatory = True),
        "controller": attr.label(default = "@test_dotnet//:sdk_toolchain", cfg = "exec", providers = [platform_common.ToolchainInfo]),
    },
)

_MANAGED_DIRECTORIES = {
    "tmp": "1777",
    "root": "0700",
    "home/builder": "0755",
}

_LLVM_BINARIES = [
    "clang",
    "lld",
    "llvm-ar",
    "llvm-config",
    "llvm-nm",
    "llvm-objcopy",
    "llvm-objdump",
    "llvm-profdata",
    "llvm-readobj",
    "llvm-strings",
]

# These LLVM drivers choose their behavior from argv[0].
_LLVM_LINKS = {
    "clang++": "clang",
    "clang-cpp": "clang",
    "ld.lld": "lld",
    "llvm-ranlib": "llvm-ar",
    "llvm-readelf": "llvm-readobj",
    "llvm-strip": "llvm-objcopy",
}

def _llvm_files(names):
    return select({
        "@platforms//cpu:aarch64": ["@worker_llvm//:" + name for name in names],
        "@platforms//cpu:x86_64": ["@worker_amd64_llvm//:" + name for name in names],
    })

def _llvm():
    major = LLVM_VERSION.split(".")[0]
    root = "usr/lib/llvm-" + major
    pkg_files(
        name = "llvm_binaries",
        srcs = _llvm_files(["bin/" + tool for tool in _LLVM_BINARIES]),
        attributes = pkg_attributes(mode = "0755"),
        prefix = root + "/bin",
        tags = ["manual"],
    )
    pkg_files(
        name = "clang_resources",
        srcs = _llvm_files(["include", "lib_legacy"]),
        excludes = _llvm_files(["all_includes"]),
        prefix = root,
        strip_prefix = strip_prefix.from_root(),
        tags = ["manual"],
    )
    pkg_files(
        name = "llvm_license",
        srcs = ["@llvm_license//file"],
        prefix = "usr/share/doc/llvm",
        tags = ["manual"],
    )
    pkg_tar(
        name = "llvm",
        extension = "tar.gz",
        mtime = 0,
        portable_mtime = False,
        stamp = 0,
        srcs = [":llvm_binaries", ":clang_resources", ":llvm_license"],
        symlinks = {
            root + "/bin/" + link: tool
            for link, tool in _LLVM_LINKS.items()
        } | {
            "usr/bin/" + tool + "-" + major: "../lib/llvm-" + major + "/bin/" + tool
            for tool in _LLVM_BINARIES + _LLVM_LINKS.keys()
        },
        tags = ["manual"],
    )

def _configuration_tar(name, **kwargs):
    # Links use 0777. Files keep the 0644 mode from pkg_files.
    pkg_tar(
        name = name,
        create_parents = False,
        mode = "0777",
        mtime = 0,
        portable_mtime = False,
        stamp = 0,
        tags = ["manual"],
        **kwargs,
    )

def worker_configuration(name = "configuration"):
    """Declare the configuration tars consumed by the worker images.

    Args:
        name: Suffix of the configuration tar target for each tier.
    """
    cacerts(
        name = "certificates",
        tags = ["manual"],
        package = "@debian_trixie//ca-certificates:data",
    )

    pkg_files(
        name = "accounts",
        srcs = [
            "etc/group",
            "etc/nsswitch.conf",
            "etc/passwd",
        ],
        prefix = "etc",
    )

    _configuration_tar(
        name = "managed_" + name,
        srcs = [":accounts"],
        empty_dirs = _MANAGED_DIRECTORIES.keys(),
        modes = _MANAGED_DIRECTORIES,
        owners = {"home/builder": "1000.1000"},
        symlinks = {
            "etc/localtime": "../usr/share/zoneinfo/Etc/UTC",
        },
    )

    _configuration_tar(
        name = "test_" + name,
        symlinks = {
            "usr/bin/sh": "bash",
            "usr/bin/awk": "mawk",
        },
    )

    _llvm()
    _native_configuration("native_" + name)

    _configuration_tar(
        name = "debug_" + name,
        symlinks = {"usr/bin/lldb": "lldb-22"},
    )

def _native_configuration(name):
    _glibc_overlay(
        name = "linker_scripts",
        src = "@debian_trixie//libc6-dev:data",
        tags = ["manual"],
    )

    pkg_files(
        name = "toolchain_manifest",
        srcs = ["worker-manifest.json"],
        renames = {"worker-manifest.json": "etc/rules-msbuild-toolchain.json"},
    )

    _configuration_tar(
        name = name,
        srcs = [":toolchain_manifest"],
        symlinks = {
            "usr/sbin/rmt": "rmt-tar",
            "usr/bin/cc": "clang-22",
            "usr/bin/c++": "clang++-22",
        } | {
            "usr/bin/" + tool: tool + "-22"
            for tool in _LLVM_BINARIES + _LLVM_LINKS.keys()
        },
        deps = [":linker_scripts"],
    )
