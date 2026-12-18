"""Source SDK actions run with a separate controller to avoid toolchain cycles."""

load("//:tests/source_sdk/source_action.bzl", "sdk_layout", "source_sdk")
load("//msbuild:defs.bzl", "MSBuildRuntimeInfo")
load("//msbuild:sdk.bzl", "msbuild_sdk")

def _prepare(ctx):
    controller = ctx.attr.host[MSBuildRuntimeInfo]
    sources = ctx.actions.declare_file(ctx.label.name + "/sources.tar")
    bootstrap = ctx.actions.declare_file(ctx.label.name + "/bootstrap.tar")
    ctx.actions.run_shell(
        inputs = depset(
            [ctx.file.source, ctx.file.signature, ctx.file.key, ctx.file.sdk, ctx.file.raw, ctx.file._script, ctx.file._pin] + ctx.files.packages + ctx.files.runner,
            transitive = [controller.files],
        ),
        outputs = [sources, bootstrap],
        arguments = [
            ctx.file.key.path,
            ctx.file.signature.path,
            controller.directory.path + "/dotnet",
            ctx.file.entry.path,
            ctx.file.source.path,
            ctx.file.sdk.path,
            ctx.file.raw.path,
            ctx.file._script.path,
            ctx.file._pin.path,
            sources.path,
            bootstrap.path,
        ] + [p.path for p in ctx.files.packages],
        command = """set -euo pipefail
export HOME=$(mktemp -d)
trap 'rm -rf "$HOME"' EXIT
gpg --batch --dearmor -o "$HOME/release.gpg" "$1"
gpgv --keyring "$HOME/release.gpg" --status-fd 1 "$2" "$5" > "$HOME/signature"
grep -F '[GNUPG:] VALIDSIG A30E1CAFB4BBD279FEC7E47CFDBF53C24DB4872E ' "$HOME/signature"
host="$3"; tool="$4"; shift 4
"$host" "$tool" prepare-sdk "$@"
""",
        mnemonic = "SourceSdkPrepare",
        progress_message = "Verifying signed .NET source and preparing offline SDK bootstrap inputs",
        execution_requirements = {"block-network": "1"},
    )
    return [DefaultInfo(files = depset([sources, bootstrap])), OutputGroupInfo(sources = depset([sources]), bootstrap = depset([bootstrap]))]

_prepare_sdk = rule(
    implementation = _prepare,
    attrs = {
        "source": attr.label(allow_single_file = True, mandatory = True),
        "signature": attr.label(allow_single_file = True, mandatory = True),
        "key": attr.label(allow_single_file = True, mandatory = True),
        "sdk": attr.label(allow_single_file = True, mandatory = True),
        "raw": attr.label(allow_single_file = True, mandatory = True),
        "packages": attr.label(mandatory = True),
        "host": attr.label(providers = [MSBuildRuntimeInfo], mandatory = True),
        "entry": attr.label(allow_single_file = True, mandatory = True),
        "runner": attr.label(mandatory = True),
        "_pin": attr.label(default = Label("//:tests/source_sdk/pin-linux-arm64-11.json"), allow_single_file = True),
        "_script": attr.label(default = Label(":build-native.sh"), allow_single_file = True),
    },
)

def source_sdk_toolchain(name):
    """Bind one VMR build to both the compiler and native execution runtime.

    Args:
        name: Repository prefix for this SDK.
    """
    inputs = "@" + name + "_inputs//:"
    controller = "@" + name + "_controller//:"
    tools = "@" + name + "_native//:"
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
    )
    for group in ["bootstrap", "sources"]:
        native.filegroup(name = group, srcs = [":prepare"], output_group = group)
    source_sdk(
        name = "archive",
        sources = ":sources",
        bootstrap = ":bootstrap",
        native_tools = tools + "archive",
        sandbox = tools + "bwrap",
        driver_sdk = controller + "sdk_host",
        driver_project = "Driver.csproj",
        driver_source = "Driver.cs",
        exec_compatible_with = [Label("@platforms//os:linux"), Label("@platforms//cpu:aarch64")],
    )
    sdk_layout(name = "layout", archive = ":archive")
    native.filegroup(name = "dotnet", srcs = [":layout"], output_group = "dotnet")
    msbuild_sdk(
        name = "sdk",
        dotnet = ":dotnet",
        files = [":layout"],
        sdk_version = "11.0.100",
        runtime_version = "11.0.0",
        runtime_identifier = "linux-arm64",
        share_native_runtime = True,
    )
