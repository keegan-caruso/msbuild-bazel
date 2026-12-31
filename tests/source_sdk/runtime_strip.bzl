"""Qualification-only stripped runtime derivative; retain the original debug tree."""

load("@rules_cc//cc:find_cc_toolchain.bzl", "find_cpp_toolchain", "use_cc_toolchain")
load("@rules_msbuild//msbuild:defs.bzl", "MSBuildRuntimeInfo")

# buildifier: disable=bzl-visibility
load("@rules_msbuild//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "controller_action", "controller_attrs")

def _stripped_runtime(ctx):
    runtime = ctx.attr.runtime[MSBuildRuntimeInfo]
    cc_toolchain = find_cpp_toolchain(ctx)
    output = ctx.actions.declare_directory(ctx.label.name + ".runtime")

    # The SDK core output group already has the correct relative paths.
    # Consume only its declared roots, never the enclosing SDK directory.
    direct = getattr(runtime, "runfiles_host", None)
    source = direct.dotnet.dirname if direct else runtime.directory.path
    inputs = direct.files if direct else runtime.files
    args = ctx.actions.args()
    args.add_all([source or ".", output, cc_toolchain.strip_executable], expand_directories = False)
    args.add_all(direct.files if direct else [runtime.directory], expand_directories = False)
    controller_action(
        ctx,
        inputs = [],
        transitive = [inputs],
        extra_tools = cc_toolchain.all_files.to_list(),
        outputs = [output],
        arguments = ["strip-runtime", args],
        mnemonic = "SourceSdkStripRuntime",
    )
    return [DefaultInfo(files = depset([output])), OutputGroupInfo(debug = inputs), MSBuildRuntimeInfo(
        directory = output,
        entry_point = runtime.entry_point,
        launch_mode = runtime.launch_mode,
        runtime_identifier = runtime.runtime_identifier,
        version = runtime.version,
        environment = runtime.environment,
        files = depset([output]),
    )]

stripped_runtime = rule(
    implementation = _stripped_runtime,
    # This fixture is native Linux ARM64. Reuse the graph toolchain layout.
    attrs = controller_attrs() | {"runtime": attr.label(providers = [MSBuildRuntimeInfo], cfg = "exec", mandatory = True)},
    toolchains = use_cc_toolchain() + [NATIVE_TOOLS],
    fragments = ["cpp"],
)
