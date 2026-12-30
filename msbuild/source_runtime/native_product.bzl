"""Standalone CoreCLR, libraries and host actions for Debian 13."""

load("//msbuild:defs.bzl", "MSBuildLayoutInfo")
load("//msbuild/private:defaults.bzl", "DOTNET_ISOLATED_ENV")
load("//msbuild/source_native:native_action.bzl", "native_graph_driver", "native_runtime")

_TOOLCHAIN = Label("//msbuild:toolchain_type")

# Extract only the native inputs from the pinned archive, retaining authored
# symlinks and nested BUILD files as data. The driver generates the three
# version files from this same checkout before sealing the source tar.
_PREPARE = """set -euo pipefail
export LC_ALL=C
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
base=runtime-$4
tar -xzf "$3" --no-same-owner --strip-components=1 -C "$scratch" \
  "$base/eng/Versions.props" "$base/eng/native" "$base/eng/common/native" "$base/src/coreclr" "$base/src/native"
out="$scratch/artifacts/obj"
mkdir -p "$out"
version="$scratch/eng/native/version"
"$1" "$2/Task.dll" versions "$scratch/eng/Versions.props" "$version/_version.h" "$version/runtime_version.h" "$version/_version.c" "$4" \
  "$out/_version.h" "$out/runtime_version.h" "$out/_version.c" "$5"
tar --sort=name --mtime=@0 --numeric-owner --owner=0 --group=0 -cf "$6" -C "$scratch" artifacts eng/common/native eng/native src/coreclr src/native
"""

def _prepare(ctx):
    tc = ctx.toolchains[_TOOLCHAIN]
    driver = ctx.attr.driver[MSBuildLayoutInfo].directory
    sources = ctx.actions.declare_file(ctx.label.name + ".tar")
    ctx.actions.run_shell(
        inputs = [ctx.file.archive],
        toolchain = _TOOLCHAIN,
        tools = depset([tc.dotnet, driver], transitive = [tc.runtime]),
        env = DOTNET_ISOLATED_ENV,
        execution_requirements = {"block-network": "1"},
        outputs = [sources],
        arguments = [tc.dotnet.path, driver.path, ctx.file.archive.path, ctx.attr.revision, ctx.attr.version, sources.path],
        command = _PREPARE,
        mnemonic = "RuntimeNativeSources",
    )
    return [DefaultInfo(files = depset([sources]))]

_sources = rule(
    implementation = _prepare,
    attrs = {
        "archive": attr.label(allow_single_file = True, mandatory = True),
        "driver": attr.label(providers = [MSBuildLayoutInfo], cfg = "exec", mandatory = True),
        "revision": attr.string(mandatory = True),
        "version": attr.string(mandatory = True),
    },
    toolchains = [_TOOLCHAIN],
)

_CORECLR = {
    "coreclr": "libcoreclr.so",
    "jit": "libclrjit.so",
    "host": "corerun",
    "gc": "libclrgc.so",
    "gcexp": "libclrgcexp.so",
    "dac": "libmscordaccore.so",
    "dbi": "libmscordbi.so",
    "trace": "libcoreclrtraceptprovider.so",
    "dump": "createdump",
}
_LIBRARIES = {
    "system_native": "libSystem.Native.so",
    "compression": "libSystem.IO.Compression.Native.so",
    "openssl": "libSystem.Security.Cryptography.Native.OpenSsl.so",
    "globalization": "libSystem.Globalization.Native.so",
    "net_security": "libSystem.Net.Security.Native.so",
}
_HOST = {
    "muxer": "dotnet",
    "fxr": "libhostfxr.so",
    "policy": "libhostpolicy.so",
}
_PRODUCTS = {"coreclr": _CORECLR, "libraries": _LIBRARIES, "host": _HOST}

def _products(component, version):
    if component == "host" and version == "11.0.1":
        return dict(_HOST, apphost = "apphost")
    return _PRODUCTS[component]

def _script(ctx):
    arch = ctx.attr.architecture
    machine = {"arm64": "aarch64", "x64": "x86_64"}[arch]
    component = ctx.attr.component
    lines = ["""set -euo pipefail
export PATH=/usr/lib/llvm-18/bin:$PATH
export CC=clang-18 CXX=clang++-18
SOURCE_DIR=$(pwd -P)
# Debian Clang records the full command line in DW_AT_producer by default.
# The command includes the unmapped source path, even in the prefix maps.
export EXTRA_CFLAGS="-gno-record-command-line -ffile-prefix-map=$SOURCE_DIR=/source -fdebug-prefix-map=$SOURCE_DIR=/source"
export EXTRA_CXXFLAGS="$EXTRA_CFLAGS" ASMFLAGS="$EXTRA_CFLAGS"
. /etc/os-release
test "$ID/$VERSION_ID" = debian/13
test "$(uname -m)" = %s
clang-18 -dumpmachine | grep -E '^%s-.*linux-gnu$'
clang-18 --version | grep -F 'clang version 18.1.8'
mkdir result""" % (machine, machine)]
    flags = "-clang18 -%s -release -numproc 4 -ninja" % arch
    if component == "coreclr":
        # DWARF 5 hashes temporary preprocessed assembly, including local
        # paths in line directives. Keep line tables without those checksums.
        lines.append('export ASMFLAGS="-gdwarf-4 $EXTRA_CFLAGS"')

        # Starting in .NET 11, runtime.proj explicitly enables the JIT in
        # the VM. Building the jit component alone only produces libclrjit.
        if ctx.attr.version == "11.0.1":
            flags += " -cmakeargs -DFEATURE_DYNAMIC_CODE_COMPILED=1"
        lines.append("./src/coreclr/build-runtime.sh %s -component runtime -component jit -component hosts" % flags)
        directory = "artifacts/bin/coreclr/linux.%s.Release/" % arch
    elif component == "libraries":
        lines.append("./src/native/libs/build-native.sh %s -outconfig qualification -configureonly" % flags)
        lines.append("cmake --build artifacts/obj/native/qualification --target System.Native System.IO.Compression.Native System.Security.Cryptography.Native.OpenSsl System.Globalization.Native System.Net.Security.Native --parallel 4")
        directory = "artifacts/obj/native/qualification/"
    else:
        lines.append("./src/native/corehost/build.sh %s -commithash %s" % (flags, ctx.attr.revision))
        directory = "artifacts/bin/linux-%s.Release/corehost/" % arch
    for filename in _products(component, ctx.attr.version).values():
        subdir = filename.removeprefix("lib").removesuffix(".so").removesuffix(".OpenSsl") + "/" if component == "libraries" else ""
        lines.append("cp " + directory + subdir + filename + " result/")
    lines.append("tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -cf result.tar -C result .")
    script = ctx.actions.declare_file(component + ".sh")
    ctx.actions.write(script, "\n".join(lines) + "\n")
    return [DefaultInfo(files = depset([script]))]

_build_script = rule(
    implementation = _script,
    attrs = {
        "architecture": attr.string(values = ["arm64", "x64"], mandatory = True),
        "component": attr.string(values = _PRODUCTS.keys(), mandatory = True),
        "version": attr.string(mandatory = True),
        "revision": attr.string(mandatory = True),
    },
)

def runtime_products(name, architecture, revision, version, tools, system_bwrap):
    """Declare the native action graph and public single-file product labels.

    Args:
        name: Raw source archive target.
        architecture: arm64 or x64.
        revision: Runtime source commit.
        version: Expected product version.
        tools: Compiler repository prefix.
        system_bwrap: Unsupported for the Debian worker.
    """
    if system_bwrap:
        fail("Omit system_bwrap for standalone runtimes on the Debian 13 worker")
    cpu = {"arm64": "aarch64", "x64": "x86_64"}[architecture]
    platform = [Label("@platforms//os:linux"), Label("@platforms//cpu:" + cpu)]
    public = ["//visibility:public"]
    native.filegroup(name = name, srcs = ["runtime.tar.gz"], visibility = public)
    native.filegroup(name = "sandbox", srcs = [tools + "bwrap"], visibility = public)
    native_graph_driver(name = "driver", sources = ["NativePreparation.cs"])
    _sources(
        name = "sources",
        archive = ":" + name,
        driver = ":driver",
        revision = revision,
        version = version,
        exec_compatible_with = platform,
    )
    for component in _PRODUCTS:
        products = _products(component, version)
        _build_script(name = component + "_script", component = component, revision = revision, architecture = architecture, version = version)
        native_runtime(
            name = "runtime_" + component,
            driver = ":driver",
            source_archive = ":sources",
            script = ":" + component + "_script",
            products = products,
            exec_compatible_with = platform,
            target_compatible_with = platform,
        )
        for group in products:
            native.filegroup(
                name = group if component == "coreclr" else component + "_" + group,
                srcs = [":runtime_" + component],
                output_group = group,
                visibility = public,
            )

def runtime_files(repository, version):
    """Map the declared host and runtime components to distribution paths.

    Args:
        repository: Apparent name of the native runtime repository.
        version: Pinned shared framework version.

    Returns:
        A label-to-path mapping for msbuild_runtime_layout.
    """
    prefix = "@" + repository + "//:"
    shared = "shared/Microsoft.NETCore.App/" + version + "/"
    files = {prefix + key: shared + path for key, path in _CORECLR.items() if key != "host"}
    files.update({prefix + "libraries_" + key: shared + path for key, path in _LIBRARIES.items()})
    files[prefix + "host_muxer"] = _HOST["muxer"]
    files[prefix + "host_fxr"] = "host/fxr/" + version + "/" + _HOST["fxr"]
    files[prefix + "host_policy"] = shared + _HOST["policy"]
    return files
