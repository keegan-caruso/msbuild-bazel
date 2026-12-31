"""Source SDK actions run with a separate controller to avoid toolchain cycles."""

load("@rules_msbuild//msbuild/source_native:worker.bzl", "SOURCE_WORKER")
load("//msbuild:defs.bzl", "MSBuildLayoutInfo", "MSBuildRuntimeInfo", "msbuild_runtime")
load("//msbuild:sdk.bzl", "msbuild_sdk")
load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "unified_artifact_tools")
load("//msbuild/private:sdk_layout_files.bzl", "MSBuildSdkLayoutInfo")
load("//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")
load("//msbuild/source_runtime:package.bzl", "runtime_package")
load(":source_action.bzl", "native_driver", "source_sdk")

def _prepare(ctx):
    sources = ctx.actions.declare_file(ctx.label.name + "/sources.tar")
    bootstrap = ctx.actions.declare_file(ctx.label.name + "/bootstrap.tar")
    common_inputs = [ctx.file.source, ctx.file.signature, ctx.file.key, ctx.file.sdk, ctx.file.raw, ctx.file._script, ctx.file._pin]
    packages = ctx.attr.packages[DefaultInfo].files
    native_tool = unified_artifact_tools(ctx)
    arguments = ctx.actions.args()
    arguments.add_all([ctx.file.key, ctx.file.signature], expand_directories = False)
    if native_tool:
        tools = [native_tool]
        arguments.add(native_tool)
        source_arg = "$4"
        dispatch = 'tool="$3"; shift 3\n"$tool" prepare-sdk "$@"'
    else:
        controller = ctx.attr.host[MSBuildRuntimeInfo]
        direct = getattr(controller, "runfiles_host", None)
        host_dotnet = direct.dotnet if direct else controller.directory.path + "/dotnet"
        host_files = direct.files if direct else controller.files
        tools = depset([ctx.file.entry], transitive = [host_files, ctx.attr.runner[DefaultInfo].files])
        arguments.add_all([host_dotnet, ctx.file.entry], expand_directories = False)
        source_arg = "$5"
        dispatch = 'host="$3"; tool="$4"; shift 4\n"$host" "$tool" prepare-sdk "$@"'
    arguments.add_all([ctx.file.source, ctx.file.sdk, ctx.file.raw, ctx.file._script, ctx.file._pin, sources, bootstrap], expand_directories = False)
    arguments.add_all(packages, expand_directories = False)
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = depset(common_inputs, transitive = [packages]),
        tools = tools,
        outputs = [sources, bootstrap],
        arguments = [arguments],
        command = """set -euo pipefail
export HOME=$(mktemp -d)
trap 'rm -rf "$HOME"' EXIT
gpg --batch --dearmor -o "$HOME/release.gpg" "$1"
gpgv --keyring "$HOME/release.gpg" --status-fd 1 "$2" %s > "$HOME/signature"
grep -F '[GNUPG:] VALIDSIG A30E1CAFB4BBD279FEC7E47CFDBF53C24DB4872E ' "$HOME/signature"
%s
""" % (source_arg, dispatch),
        mnemonic = "SourceSdkPrepare",
        progress_message = "Verifying signed .NET source and preparing offline SDK bootstrap inputs",
        execution_requirements = {"block-network": "1"},
    )
    return [DefaultInfo(files = depset([sources, bootstrap])), OutputGroupInfo(sources = depset([sources]), bootstrap = depset([bootstrap]))]

_prepare_sdk = rule(
    implementation = _prepare,
    exec_compatible_with = SOURCE_WORKER,
    toolchains = [NATIVE_TOOLS, SHELL_TOOLCHAIN],
    attrs = {
        "source": attr.label(allow_single_file = True, mandatory = True),
        "signature": attr.label(allow_single_file = True, mandatory = True),
        "key": attr.label(allow_single_file = True, mandatory = True),
        "sdk": attr.label(allow_single_file = True, mandatory = True),
        "raw": attr.label(allow_single_file = True, mandatory = True),
        "packages": attr.label(mandatory = True),
        "host": attr.label(providers = [MSBuildRuntimeInfo], mandatory = True, cfg = "exec"),
        "entry": attr.label(allow_single_file = True, mandatory = True, cfg = "exec"),
        "runner": attr.label(mandatory = True, cfg = "exec"),
        "_pin": attr.label(default = Label(":pin-linux-arm64-11.json"), allow_single_file = True),
        "_script": attr.label(default = Label(":build-native.sh"), allow_single_file = True),
    },
)

def _sdk_layout(ctx):
    # Pin a single execution configuration for the compiler, optional archive
    # and runtime-only projection, even when requested as top-level targets.
    product = ctx.attr.product
    groups = product[OutputGroupInfo]
    return [product[MSBuildSdkLayoutInfo], DefaultInfo(files = product[DefaultInfo].files), OutputGroupInfo(
        dotnet = groups.dotnet,
        modes = groups.modes,
        components = getattr(groups, "components", depset()),
        profile = getattr(groups, "profile", groups.evidence),
    )]

_sdk_view = rule(
    implementation = _sdk_layout,
    attrs = {"product": attr.label(mandatory = True, cfg = "exec")},
)

def _archive(ctx):
    # The installer modes and relative symlink targets arrive in sdk.modes
    # at execution time. pkg_tar 1.4.0 dereferences files in tree artifacts
    # and cannot reconstruct those links from a generated manifest.
    dotnet_files = ctx.attr.layout[OutputGroupInfo].dotnet.to_list()
    mode_files = ctx.attr.layout[OutputGroupInfo].modes.to_list()
    if len(dotnet_files) != 1 or len(mode_files) != 1:
        fail("SDK archive requires one dotnet executable and one modes file")
    root = dotnet_files[0].dirname
    modes = mode_files[0]
    archive = ctx.actions.declare_file(ctx.label.name + ".generated/sdk.tar.gz")
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = depset([modes], transitive = [ctx.attr.layout[DefaultInfo].files]),
        outputs = [archive],
        arguments = [root, modes.path, archive.path],
        command = """set -euo pipefail
stage=$(mktemp -d)
chmod 755 "$stage"
trap 'rm -rf "$stage"' EXIT
# Bazel's sandbox may use links for every input. Restore only the relative
# links from the original installer tree, along with the original modes.
while IFS=$'\\t' read -r path mode link; do
    case "/$path/" in */../*|*/./*|*//*) exit 1;; esac
    if [[ -n "$link" ]]; then
        [[ "$link" != /* ]]
        ln -s -- "$link" "$stage/$path"
    elif [[ -d "$1/$path" ]]; then
        mkdir -m "$mode" "$stage/$path"
    else
        install -m "$mode" "$1/$path" "$stage/$path"
    fi
done < "$2"
LC_ALL=C tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -I 'gzip -n' -cf "$3" -C "$stage" .
""",
        mnemonic = "SourceSdkArchive",
        progress_message = "Packaging the source-built SDK for distribution",
    )
    return [DefaultInfo(files = depset([archive]))]

_sdk_archive = rule(
    implementation = _archive,
    toolchains = [SHELL_TOOLCHAIN],
    attrs = {"layout": attr.label(mandatory = True)},
)

def _runtime_layout(ctx):
    root = ctx.actions.declare_directory(ctx.label.name)

    # Avoid fetching the compiler and packs when only the runtime is requested.
    names = ["dotnet", "host", "shared", "LICENSE.txt", "ThirdPartyNotices.txt"]
    layout = ctx.attr.sdk[MSBuildSdkLayoutInfo]
    if any([name not in layout.runtime_roots for name in names]):
        fail("Missing VMR runtime components")
    args = ctx.actions.args()
    args.add_all([root, ctx.attr.revision], expand_directories = False)
    args.add_all(layout.runtime, expand_directories = False)
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = layout.runtime,
        outputs = [root],
        arguments = [args],
        command = """set -euo pipefail
mkdir -p "$1"
cp -pRL "${@:3}" "$1/"
test -x "$1/dotnet"
test -f "$1/host/fxr/11.0.1/libhostfxr.so"
for framework in Microsoft.NETCore.App Microsoft.AspNetCore.App; do
    stamp="$1/shared/$framework/11.0.1/.version"
    if [[ "$(head -n 1 "$stamp")" != "$2" || "$(sed -n '2p' "$stamp")" != 11.0.1 ]]; then
        echo "Expected $framework 11.0.1 from VMR commit $2" >&2
        exit 1
    fi
done
""",
        mnemonic = "SourceRuntimeLayout",
        progress_message = "Staging the .NET and ASP.NET Core 11.0.1 runtimes",
    )
    return [DefaultInfo(files = depset([root])), MSBuildLayoutInfo(directory = root)]

_source_runtime_layout = rule(
    implementation = _runtime_layout,
    toolchains = [SHELL_TOOLCHAIN],
    attrs = {
        "sdk": attr.label(providers = [MSBuildSdkLayoutInfo], mandatory = True),
        "revision": attr.string(mandatory = True),
    },
)

def source_sdk_toolchain(name, runtime_only, revision, components = False, split_fsharp = False):
    """Bind one VMR build to both the compiler and native execution runtime.

    Args:
        name: Repository prefix for this SDK.
        runtime_only: Expose the runtime without registering compiler toolchains.
        components: Build the VMR in independently cached stages.
        split_fsharp: Cache F# separately from the other compiler dependencies.
        revision: Expected VMR commit in both shared frameworks.
    """
    inputs = "@" + name + "_inputs//:"
    controller = "@" + name + "_controller//:"
    platforms = [Label("@platforms//os:linux"), Label("@platforms//cpu:aarch64")]
    _prepare_sdk(
        name = "prepare",
        source = inputs + "source.tar.gz",
        signature = inputs + "source.sig",
        key = inputs + "key.asc",
        raw = inputs + "raw.tar.gz",
        sdk = inputs + "rc.tar.gz",
        packages = inputs + "packages",
        host = controller + "sdk_host",
        entry = controller + "sdk_runner",
        runner = controller + "sdk_runner_payload",
        exec_compatible_with = platforms,
    )
    for group in ["bootstrap", "sources"]:
        native.filegroup(name = group, srcs = [":prepare"], output_group = group)
    native_driver(
        name = "driver",
        driver_sdk = controller + "sdk_host",
        driver_project = "Driver.csproj",
        driver_source = "Driver.cs",
        exec_compatible_with = platforms,
    )
    source_sdk(
        name = "product",
        split_fsharp = split_fsharp,
        stages = [Label(":runtime.sh"), Label(":compiler.sh")] if components else [],
        sources = ":sources",
        bootstrap = ":bootstrap",
        driver = ":driver",
        exec_compatible_with = platforms,
    )
    view = "sdk_layout" if runtime_only else "layout"
    _sdk_view(name = view, product = ":product", exec_compatible_with = platforms)
    if runtime_only:
        _source_runtime_layout(
            name = "layout",
            sdk = ":" + view,
            revision = revision,
            exec_compatible_with = platforms,
            target_compatible_with = platforms,
        )
        msbuild_runtime(
            name = "runtime",
            source_revision = revision,
            frameworks = ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"],
            layout = ":layout",
            entry_point = "dotnet",
            runtime_identifier = "linux-arm64",
            version = "11.0.1",
            target_compatible_with = platforms,
        )
        runtime_package(name = "runtime_package", constraints = platforms)
        return
    native.alias(name = "runtime", actual = ":sdk_runtime")
    native.alias(name = "files", actual = ":sdk_files")
    _sdk_archive(name = "archive", layout = ":layout", exec_compatible_with = platforms)
    native.filegroup(name = "dotnet", srcs = [":layout"], output_group = "dotnet")
    msbuild_sdk(
        name = "sdk",
        source_revision = revision,
        frameworks = ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"],
        dotnet = ":dotnet",
        files = [":layout"],
        sdk_version = "11.0.101",
        runtime_version = "11.0.1",
        runtime_identifier = "linux-arm64",
        share_native_runtime = True,
    )
