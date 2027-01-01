"""Framework-dependent execution views of the .NET 11 source runtime."""

load("@msbuild_vmr_versions//:versions.bzl", _VERSION = "RUNTIME_VERSION")
load("//msbuild:defs.bzl", "MSBuildLayoutInfo", "msbuild_runtime")
load("//msbuild/private:paths.bzl", "RUNTIME_TOOLCHAIN", "safe_relative_path")
load("//msbuild/private:sdk_bootstrap.bzl", "sdk_runtime_toolchain")
load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS")
load("//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")

NativeRuntimeInfo = provider(
    "Native files available independently of the reassembled runtime tree.",
    fields = {
        "libraries": "Runtime-relative path to declared library File.",
        "dotnet": "Verified muxer.",
        "host": "Host resolver tree.",
        "core": "Core framework without the individual libraries.",
        "web": "ASP.NET Core framework.",
    },
)

_CORE = "Microsoft.NETCore.App"
_WEB = "Microsoft.AspNetCore.App"

def _project(ctx, inputs, output, arguments, command, mnemonic):
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = inputs,
        outputs = [output],
        arguments = arguments,
        command = command,
        mnemonic = mnemonic,
        execution_requirements = {"block-network": "1"},
    )
    return DefaultInfo(files = depset([output]))

def _library_path(library):
    # HostFXR belongs to the muxer, the other libraries to the core framework.
    prefix = "host/fxr" if library.startswith("libhostfxr.") else "shared/" + _CORE
    return prefix + "/" + _VERSION + "/" + library

def _link_library(ctx, file):
    output = ctx.actions.declare_file(ctx.label.name + "/" + ctx.attr.library)
    ctx.actions.symlink(output = output, target_file = file)
    return [DefaultInfo(files = depset([output]))]

def _layout_library(ctx):
    layout = ctx.attr.layout[MSBuildLayoutInfo]
    path = _library_path(ctx.attr.library)
    member = getattr(layout, "static_files", {}).get(path)
    if member:
        return _link_library(ctx, member)
    output = ctx.actions.declare_file(ctx.label.name + "/" + ctx.attr.library)
    source = layout.directory
    return [_project(ctx, [source], output, [source.path, path, output.path], 'umask 022; cp -pL "$1/$2" "$3"', "SourceRuntimeLibrary")]

def _native_library(ctx):
    path = _library_path(ctx.attr.library)
    libraries = ctx.attr.layout[NativeRuntimeInfo].libraries
    if path not in libraries:
        fail("Missing declared native runtime library: " + path)
    return _link_library(ctx, libraries[path])

def _native_framework(ctx):
    parts = ctx.attr.layout[NativeRuntimeInfo]
    output = ctx.actions.declare_directory(ctx.label.name)

    # Stage the selected files under one physical root for muxer discovery.
    # Copy the individual libraries first, before the immutable directories.
    members = dict(parts.libraries)
    members["dotnet"] = parts.dotnet
    members["host/fxr/" + _VERSION] = parts.host
    members["shared/" + _CORE + "/" + _VERSION] = parts.core
    if _WEB in ctx.attr.frameworks:
        members["shared/" + _WEB + "/" + _VERSION] = parts.web
    arguments = [output.path, _VERSION]
    for path, member in members.items():
        src = member.path + "/fxr/" + _VERSION if member == parts.host else member.path
        arguments.extend([src, path])
    command = """set -eu
umask 022
out=$1 version=$2
shift 2
while (( $# )); do
    dst=$out/$2
    if [[ -d $1 ]]; then
        mkdir -p "$dst"
        cp -pRL "$1/." "$dst/"
    else
        mkdir -p "${dst%/*}"
        cp -pL "$1" "$dst"
    fi
    shift 2
done
test -x "$out/dotnet"
test -f "$out/host/fxr/$version/libhostfxr.so"
"""
    return [_project(ctx, members.values(), output, arguments, command, "SourceRuntimeFramework"), MSBuildLayoutInfo(directory = output)]

def _layout_framework(ctx):
    source = ctx.attr.layout[MSBuildLayoutInfo].directory

    # The muxer resolves its physical path before probing adjacent frameworks.
    # Separate trees prevent an undeclared framework leaking through a sibling
    # symlink, even if the web runtime was built in the same output base.
    output = ctx.actions.declare_directory(ctx.label.name)
    arguments = [source.path, output.path, _VERSION] + ctx.attr.frameworks
    command = """set -eu
umask 022
src="$1" out="$2" version="$3"
shift 3
mkdir -p "$out/host/fxr"
cp -pL "$src/dotnet" "$out/dotnet"
cp -pRL "$src/host/fxr/$version" "$out/host/fxr/"
for framework in "$@"; do
    mkdir -p "$out/shared/$framework"
    cp -pRL "$src/shared/$framework/$version" "$out/shared/$framework/"
done
"""
    return [_project(ctx, [source], output, arguments, command, "SourceRuntimeFramework"), MSBuildLayoutInfo(directory = output)]

def _library_rule(implementation, provider):
    return rule(
        implementation = implementation,
        attrs = {
            "layout": attr.label(providers = [provider], mandatory = True),
            "library": attr.string(mandatory = True),
        },
        toolchains = [SHELL_TOOLCHAIN],
    )

def _framework_rule(implementation, provider):
    return rule(
        implementation = implementation,
        attrs = {
            "layout": attr.label(providers = [provider], mandatory = True),
            "frameworks": attr.string_list(mandatory = True, allow_empty = False),
        },
        toolchains = [SHELL_TOOLCHAIN],
    )

_layout_library_rule = _library_rule(_layout_library, MSBuildLayoutInfo)
_native_library_rule = _library_rule(_native_library, NativeRuntimeInfo)
_layout_framework_rule = _framework_rule(_layout_framework, MSBuildLayoutInfo)
_native_framework_rule = _framework_rule(_native_framework, NativeRuntimeInfo)

def source_runtime_views(name, layout, rid, native_libraries = [], **kwargs):
    """Expose runtime hosts and individual native libraries independently of compilation.

    Args:
        name: Prefix for the core, aspnetcore and native library targets.
        layout: Complete source runtime directory providing MSBuildLayoutInfo.
        rid: Execution runtime identifier.
        native_libraries: Native library basenames to expose as <name>_<basename>.
        **kwargs: Common target attributes such as visibility, testonly and tags.
    """
    _views(name, layout, rid, native_libraries, _layout_framework_rule, _layout_library_rule, kwargs)

def native_runtime_views(name, layout, rid, native_libraries = [], **kwargs):
    """Project hosts and direct library references from declared native runtime components.

    Args:
        name: Prefix for the core, aspnetcore and native library targets.
        layout: Target providing NativeRuntimeInfo, such as system_native_sdk.
        rid: Execution runtime identifier.
        native_libraries: Native library basenames to expose as <name>_<basename>.
        **kwargs: Common target attributes such as visibility, testonly and tags.
    """
    _views(name, layout, rid, native_libraries, _native_framework_rule, _native_library_rule, kwargs)

def _views(name, layout, rid, native_libraries, framework_rule, library_rule, kwargs):
    if rid not in ["linux-arm64", "linux-x64", "osx-arm64", "osx-x64"]:
        fail("Runtime views require a Linux or macOS runtime identifier")
    constraints = SDK_PLATFORMS[rid]
    for suffix, frameworks in [("core", [_CORE]), ("aspnetcore", [_CORE, _WEB])]:
        host = name + "_" + suffix
        framework_rule(name = host + "_layout", layout = layout, frameworks = frameworks, target_compatible_with = constraints, **kwargs)
        msbuild_runtime(
            name = host,
            layout = ":" + host + "_layout",
            entry_point = "dotnet",
            frameworks = frameworks,
            runtime_identifier = rid,
            version = _VERSION,
            env = {
                "DOTNET_ADDITIONAL_DEPS": "",
                "DOTNET_SHARED_STORE": "",
                "DOTNET_STARTUP_HOOKS": "",
                "DYLD_LIBRARY_PATH": "",
                "LD_LIBRARY_PATH": "",
            },
            target_compatible_with = constraints,
            **kwargs,
        )
        sdk_runtime_toolchain(name = host + "_toolchain", runtime = ":" + host, **kwargs)
        native.toolchain(
            name = host + "_registered",
            toolchain = ":" + host + "_toolchain",
            toolchain_type = RUNTIME_TOOLCHAIN,
            target_compatible_with = constraints,
            **kwargs,
        )
    extension = ".so" if rid.startswith("linux-") else ".dylib"
    for library in native_libraries:
        if not safe_relative_path(library) or "/" in library or not library.startswith("lib") or not library.endswith(extension):
            fail("Expected a native library basename, got " + library)
        library_rule(name = name + "_" + library, layout = layout, library = library, target_compatible_with = constraints, **kwargs)
