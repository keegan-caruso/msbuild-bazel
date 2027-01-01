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

def _project(ctx):
    layout = ctx.attr.layout[MSBuildLayoutInfo]
    source = layout.directory
    inputs = [source]
    parts = ctx.attr.layout[NativeRuntimeInfo] if NativeRuntimeInfo in ctx.attr.layout else None
    library = ctx.attr.library
    if library:
        # Project a single file for tests loading this component explicitly.
        # HostFXR belongs to the muxer, the other libraries to the core framework.
        prefix = "host/fxr" if library.startswith("libhostfxr.") else "shared/" + _CORE
        output = ctx.actions.declare_file(ctx.label.name + "/" + library)
        path = prefix + "/" + _VERSION + "/" + library
        member = getattr(layout, "static_files", {}).get(path)
        if parts:
            member = parts.libraries.get(path, member)
        if member:
            ctx.actions.symlink(output = output, target_file = member)
            return [DefaultInfo(files = depset([output]))]
        arguments = [source.path, path, output.path]
        command = 'umask 022; cp -pL "$1/$2" "$3"'
    elif parts:
        output = ctx.actions.declare_directory(ctx.label.name)

        # Stage the selected files under one physical root for muxer discovery.
        # Copy the individual libraries first, before the immutable directories.
        members = dict(parts.libraries)
        members["dotnet"] = parts.dotnet
        members["host/fxr/" + _VERSION] = parts.host
        members["shared/" + _CORE + "/" + _VERSION] = parts.core
        if _WEB in ctx.attr.frameworks:
            members["shared/" + _WEB + "/" + _VERSION] = parts.web
        inputs = members.values()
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
    else:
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
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = inputs,
        outputs = [output],
        arguments = arguments,
        command = command,
        mnemonic = "SourceRuntimeLibrary" if library else "SourceRuntimeFramework",
        execution_requirements = {"block-network": "1"},
    )
    result = [DefaultInfo(files = depset([output]))]
    if not library:
        result.append(MSBuildLayoutInfo(directory = output))
    return result

_projection = rule(
    implementation = _project,
    attrs = {
        "layout": attr.label(providers = [MSBuildLayoutInfo], mandatory = True),
        "library": attr.string(),
        "frameworks": attr.string_list(),
    },
    toolchains = [SHELL_TOOLCHAIN],
)

def source_runtime_views(name, layout, rid, native_libraries = [], **kwargs):
    """Expose runtime hosts and individual native libraries independently of compilation.

    Args:
        name: Prefix for the core, aspnetcore and native library targets.
        layout: Complete source runtime layout (for example, a system_native_sdk target).
        rid: Execution runtime identifier.
        native_libraries: Native library basenames to expose as <name>_<basename>.
        **kwargs: Common target attributes such as visibility, testonly and tags.
    """
    if rid not in ["linux-arm64", "linux-x64", "osx-arm64", "osx-x64"]:
        fail("Runtime views require a Linux or macOS runtime identifier")
    constraints = SDK_PLATFORMS[rid]
    for suffix, frameworks in [("core", [_CORE]), ("aspnetcore", [_CORE, _WEB])]:
        host = name + "_" + suffix
        _projection(name = host + "_layout", layout = layout, frameworks = frameworks, target_compatible_with = constraints, **kwargs)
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
        _projection(name = name + "_" + library, layout = layout, library = library, target_compatible_with = constraints, **kwargs)
