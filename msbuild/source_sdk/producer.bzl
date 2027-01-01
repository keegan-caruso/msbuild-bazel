"""Source SDK actions run with a separate controller to avoid toolchain cycles."""

load("@rules_msbuild//msbuild/source_native:worker.bzl", "worker_constraints")
load("@rules_shell//shell:sh_binary.bzl", "sh_binary")
load("@rules_shell//shell:sh_test.bzl", "sh_test")
load("//msbuild:defs.bzl", "MSBuildLayoutInfo", "msbuild_runtime")
load("//msbuild:sdk.bzl", "msbuild_sdk")
load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "controller_action", "controller_attrs", "controller_labels", "unified_artifact_tools")
load("//msbuild/private:sdk_layout_files.bzl", "MSBuildSdkLayoutInfo")
load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS")
load("//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")
load("//msbuild/source_runtime:package.bzl", "runtime_package")
load(":source_action.bzl", "source_sdk")

def _prepare(ctx):
    sources = ctx.actions.declare_file(ctx.label.name + "/sources.tar")
    bootstrap = ctx.actions.declare_file(ctx.label.name + "/bootstrap.tar")
    components = [ctx.actions.declare_file(ctx.label.name + "/" + name + ".tar") for name in ["runtime", "compiler", "fsharp", "aspnetcore"]] if ctx.attr.components else []
    common_inputs = [ctx.file.source, ctx.file.signature, ctx.file.key, ctx.file.sdk, ctx.file.raw, ctx.file.script, ctx.file.pin]
    packages = ctx.attr.packages[DefaultInfo].files

    # Released ArtifactTools versions predate the separate ASP.NET source archive.
    native_tool = None if components else unified_artifact_tools(ctx)
    arguments = ctx.actions.args()
    arguments.add_all([ctx.file.key, ctx.file.signature], expand_directories = False)
    if native_tool:
        tools = [native_tool]
        arguments.add(native_tool)
        source_arg = "$4"
        dispatch = 'tool="$3"; shift 3\n"$tool" prepare-sdk "$@"'
    else:
        controller = ctx.attr.controller[platform_common.ToolchainInfo]
        tools = depset([controller.dotnet, controller.runner], transitive = [controller.runtime, controller.runner_support])
        arguments.add_all([controller.dotnet, controller.runner], expand_directories = False)
        source_arg = "$5"
        dispatch = 'host="$3"; tool="$4"; shift 4\n"$host" "$tool" prepare-sdk "$@"'
    arguments.add_all([ctx.file.source, ctx.file.sdk, ctx.file.raw, ctx.file.script, ctx.file.pin, sources, bootstrap], expand_directories = False)
    if components:
        arguments.add("--split-sources")
    arguments.add_all(packages, expand_directories = False)
    outputs = [sources, bootstrap] + components
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = depset(common_inputs, transitive = [packages]),
        tools = tools,
        outputs = outputs,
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
    return [
        DefaultInfo(files = depset(outputs)),
        OutputGroupInfo(sources = depset([sources]), bootstrap = depset([bootstrap]), component_sources = depset(components)),
    ]

_prepare_sdk = rule(
    implementation = _prepare,
    toolchains = [NATIVE_TOOLS, SHELL_TOOLCHAIN],
    attrs = controller_attrs() | {
        "components": attr.bool(),
        "source": attr.label(allow_single_file = True, mandatory = True),
        "signature": attr.label(allow_single_file = True, mandatory = True),
        "key": attr.label(allow_single_file = True, mandatory = True),
        "sdk": attr.label(allow_single_file = True, mandatory = True),
        "raw": attr.label(allow_single_file = True, mandatory = True),
        "packages": attr.label(mandatory = True),
        "pin": attr.label(mandatory = True, allow_single_file = True),
        "script": attr.label(mandatory = True, allow_single_file = True),
    },
)

def _sdk_layout(ctx):
    # Pin a single execution configuration for the compiler, optional archive
    # and runtime-only projection, even when requested as top-level targets.
    product = ctx.attr.product
    groups = product[OutputGroupInfo]
    components = getattr(groups, "components", depset())
    return [product[MSBuildSdkLayoutInfo], DefaultInfo(files = product[DefaultInfo].files), OutputGroupInfo(
        dotnet = groups.dotnet,
        modes = groups.modes,
        components = components,
        profile = getattr(groups, "profile", groups.evidence),
        **{"component_" + tree.basename: depset([tree]) for tree in components.to_list()},
    )]

_sdk_view = rule(
    implementation = _sdk_layout,
    attrs = {"product": attr.label(mandatory = True, cfg = "exec")},
)

def _archive(ctx):
    # The manifest records the installer metadata before Bazel stages the tree.
    dotnet_files = ctx.attr.layout[OutputGroupInfo].dotnet.to_list()
    mode_files = ctx.attr.layout[OutputGroupInfo].modes.to_list()
    if len(dotnet_files) != 1 or len(mode_files) != 1:
        fail("SDK archive requires one dotnet executable and one modes file")
    root = dotnet_files[0].dirname
    modes = mode_files[0]
    archive = ctx.actions.declare_file(ctx.label.name + ".generated/sdk.tar.gz")
    controller_action(
        ctx,
        inputs = [modes],
        transitive = [ctx.attr.layout[DefaultInfo].files],
        outputs = [archive],
        arguments = ["sdk-archive", root, archive.path, modes.path],
        execution_requirements = {"block-network": "1"},
        mnemonic = "SourceSdkArchive",
        progress_message = "Packaging the source-built SDK for distribution",
    )
    return [DefaultInfo(files = depset([archive]))]

_sdk_archive = rule(
    implementation = _archive,
    toolchains = [NATIVE_TOOLS],
    attrs = controller_attrs() | {"layout": attr.label(mandatory = True)},
)

def _runtime_layout(ctx):
    root = ctx.actions.declare_directory(ctx.label.name)

    # Avoid fetching the compiler and packs when only the runtime is requested.
    names = ["dotnet", "host", "shared", "LICENSE.txt", "ThirdPartyNotices.txt"]
    layout = ctx.attr.sdk[MSBuildSdkLayoutInfo]
    if any([name not in layout.runtime_roots for name in names]):
        fail("Missing VMR runtime components")
    controller_action(
        ctx,
        inputs = [],
        transitive = [layout.runtime],
        outputs = [root],
        arguments = ["source-runtime-layout", root.path, ctx.attr.revision] + [layout.runtime_roots[name].path for name in names],
        mnemonic = "SourceRuntimeLayout",
        progress_message = "Staging the .NET and ASP.NET Core 11.0.1 runtimes",
    )
    return [DefaultInfo(files = depset([root])), MSBuildLayoutInfo(directory = root)]

source_runtime_layout = rule(
    implementation = _runtime_layout,
    toolchains = [NATIVE_TOOLS],
    attrs = controller_attrs() | {
        "sdk": attr.label(providers = [MSBuildSdkLayoutInfo], mandatory = True),
        "revision": attr.string(mandatory = True),
    },
)

def source_sdk_toolchain(name, rid, runtime_only, revision, components = False, split_fsharp = False):
    """Bind one VMR build to both the compiler and native execution runtime.

    Args:
        name: Repository prefix for this SDK.
        rid: Linux SDK and worker runtime identifier.
        runtime_only: Expose the runtime without registering compiler toolchains.
        components: Build the VMR in independently cached stages.
        split_fsharp: Cache F# separately from the other compiler dependencies.
        revision: Expected VMR commit in both shared frameworks.
    """
    inputs = "@" + name + "_inputs//:"
    controller = "@" + name + "_controller//:"
    platforms = SDK_PLATFORMS[rid]
    _prepare_sdk(
        name = "prepare",
        components = components,
        source = inputs + "source.tar.gz",
        signature = inputs + "source.sig",
        key = inputs + "key.asc",
        raw = inputs + "raw.tar.gz",
        sdk = inputs + "rc.tar.gz",
        packages = inputs + "packages",
        pin = inputs + "pin.json",
        script = ":build-native.sh",
        exec_compatible_with = worker_constraints("source_build", rid),
        **controller_labels(controller),
    )
    for group in ["bootstrap", "sources", "component_sources"]:
        native.filegroup(name = group, srcs = [":prepare"], output_group = group)
    source_sdk(
        name = "product",
        split_fsharp = split_fsharp,
        stages = [Label(":runtime.sh"), Label(":compiler.sh")] if components else [],
        sources = ":sources",
        component_sources = ":component_sources" if components else None,
        bootstrap = ":bootstrap",
        rid = rid,
    )
    view = "sdk_layout" if runtime_only else "layout"
    _sdk_view(name = view, product = ":product", exec_compatible_with = platforms)
    if runtime_only:
        source_runtime_layout(
            name = "layout",
            sdk = ":" + view,
            revision = revision,
            exec_compatible_with = platforms,
            target_compatible_with = platforms,
            **controller_labels(controller),
        )
        msbuild_runtime(
            name = "runtime",
            source_revision = revision,
            frameworks = ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"],
            layout = ":layout",
            entry_point = "dotnet",
            runtime_identifier = rid,
            version = "11.0.1",
            target_compatible_with = platforms,
        )
        runtime_package(name = "runtime_package", constraints = platforms, controller = controller)
        return
    native.alias(name = "controller", actual = controller + "sdk_toolchain")
    native.alias(name = "runtime", actual = ":sdk_runtime")
    native.alias(name = "files", actual = ":sdk_files")
    if components:
        for part in ["runtime", "compiler"] + (["fsharp"] if split_fsharp else []):
            group = "component_" + part
            native.filegroup(name = group, srcs = [":layout"], output_group = group)
    _sdk_archive(name = "archive", layout = ":layout", exec_compatible_with = platforms, **controller_labels(controller))
    native.filegroup(name = "dotnet", srcs = [":layout"], output_group = "dotnet")
    sdk = "11.0.101"
    runtime = "11.0.1"
    sh_binary(
        name = "distribution",
        srcs = [Label(":distribution.sh")],
        args = ["$(rootpath :archive)", rid, sdk, runtime],
        data = [":archive"],
        tags = ["manual"],
    )
    sh_test(
        name = "compiler_test",
        srcs = [Label(":compiler-test.sh")],
        args = ["$(rootpath :dotnet)", sdk],
        data = [":dotnet", ":layout"],
        tags = ["manual"],
        target_compatible_with = platforms,
    )
    msbuild_sdk(
        name = "sdk",
        source_revision = revision,
        frameworks = ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"],
        dotnet = ":dotnet",
        files = [":layout"],
        sdk_version = sdk,
        runtime_version = runtime,
        runtime_identifier = rid,
        share_native_runtime = True,
    )
