"""Debian filesystem overlays for the graph, test, native and debugger layers."""

load("@rules_distroless//distroless:defs.bzl", "cacerts")
load("@rules_pkg//pkg:mappings.bzl", "pkg_files")
load("@rules_pkg//pkg:tar.bzl", "pkg_tar")
load("@rules_python//python:defs.bzl", "py_binary")

_MANAGED_DIRECTORIES = {
    "tmp": "1777",
    "root": "0700",
    "home/builder": "0755",
}

_LLVM_TOOLS = [
    "clang",
    "clang++",
    "clang-cpp",
    "lld",
    "ld.lld",
    "llvm-ar",
    "llvm-nm",
    "llvm-objcopy",
    "llvm-objdump",
    "llvm-ranlib",
    "llvm-readelf",
    "llvm-strip",
    "llvm-config",
    "llvm-profdata",
]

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
        mode = "0644",
        tags = ["manual"],
        package = "@debian_trixie//ca-certificates/arm64:data",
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

    _native_configuration("native_" + name)

    _configuration_tar(
        name = "debug_" + name,
        symlinks = {"usr/bin/lldb": "lldb-22"},
    )

def _native_configuration(name):
    py_binary(
        name = "glibc",
        srcs = ["glibc.py"],
        legacy_create_init = False,
    )

    native.genrule(
        name = "linker_scripts",
        srcs = ["@debian_trixie//libc6-dev/arm64:data"],
        outs = ["linker_scripts.tar"],
        cmd = "$(execpath :glibc) $(SRCS) $@",
        tools = [":glibc"],
        tags = ["manual"],
    )

    pkg_files(
        name = "toolchain_manifest",
        srcs = ["debian-trixie.lock.json"],
        renames = {"debian-trixie.lock.json": "etc/rules-msbuild-toolchain.json"},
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
            for tool in _LLVM_TOOLS
        },
        deps = [":linker_scripts"],
    )
