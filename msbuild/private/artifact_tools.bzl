"""Execution tools shared by bootstrap, graph and artifact actions."""

load(":defaults.bzl", "ACTION_ENV")
load(":paths.bzl", "RUNTIME_TOOLCHAIN", "TOOLCHAIN", "runfile")

LAUNCH_TOOLCHAINS = [
    config_common.toolchain_type(RUNTIME_TOOLCHAIN, mandatory = False),
]
ARTIFACT_TOOLCHAINS = [TOOLCHAIN]

def artifact_action(ctx, arguments, inputs, transitive = [], extra_tools = depset(), env = {}, controller = None, **kwargs):
    """Run ArtifactTools built by the execution SDK.

    Args:
        ctx: Rule context.
        arguments: ArtifactTools command and parameters.
        inputs: Direct request and data files.
        transitive: Additional input depsets.
        extra_tools: Additional execution-platform tools invoked by ArtifactTools.
        env: Additional action-specific environment variables.
        controller: Explicit SDK for actions that produce the registered SDK.
        **kwargs: Remaining ctx.actions.run options.
    """
    sdk = controller or ctx.toolchains[TOOLCHAIN]
    ctx.actions.run(
        executable = sdk.dotnet,
        toolchain = None if controller else TOOLCHAIN,
        env = env | ACTION_ENV,
        tools = depset([sdk.runner], transitive = [sdk.runtime, sdk.runner_support, extra_tools]),
        arguments = [sdk.runner.path] + arguments,
        inputs = depset(inputs, transitive = transitive),
        **kwargs,
    )

def controller_attrs():
    """Require a bootstrap SDK independently of consumer toolchain resolution."""
    return {"controller": attr.label(cfg = "exec", providers = [platform_common.ToolchainInfo], mandatory = True)}

def controller_labels(controller):
    """Bind a producer to the bootstrap SDK repository's managed helper."""
    label = controller.same_package_label("sdk_toolchain") if type(controller) == "Label" else controller + "sdk_toolchain"
    return {"controller": label}

def controller_action(ctx, **kwargs):
    """Use the controller SDK before a source-built compiler is available.

    Args:
        ctx: Rule with controller_attrs.
        **kwargs: artifact_action arguments, including inputs and outputs.
    """
    artifact_action(ctx, controller = ctx.attr.controller[platform_common.ToolchainInfo], **kwargs)

_OS_CONSTRAINTS = {
    "linux": "_launcher_linux_constraint",
    "osx": "_launcher_osx_constraint",
    "win": "_launcher_windows_constraint",
}

_CPU_CONSTRAINTS = {
    "x64": "_launcher_x64",
    "arm64": "_launcher_arm64",
}

def _matches_target(ctx, rid):
    if "-" not in rid:
        return False
    os_name, cpu_name = rid.split("-", 1)
    os_attr = _OS_CONSTRAINTS.get(os_name)
    cpu_attr = _CPU_CONSTRAINTS.get(cpu_name)
    return bool(os_attr and cpu_attr and
                ctx.target_platform_has_constraint(getattr(ctx.attr, os_attr)[platform_common.ConstraintValueInfo]) and
                ctx.target_platform_has_constraint(getattr(ctx.attr, cpu_attr)[platform_common.ConstraintValueInfo]))

def managed_launcher_env(ctx, tc):
    """Use portable IL for SDK dependencies compiled on another platform.

    Args:
        ctx: Launcher rule context.
        tc: Execution SDK that supplied the adapter's dependencies.

    Returns:
        Environment overrides for the target launcher only.
    """

    # The worker SDK copies ReadyToRun images (e.g. System.CommandLine)
    # beside the portable adapter. A foreign CLR cannot load their native code.
    return {} if _matches_target(ctx, tc.runtime_identifier) else {"DOTNET_ReadyToRun": "0"}

def target_sdk(ctx, tc, purpose):
    """Select the SDK runfiles for a launcher, never the worker's foreign host.

    Args:
        ctx: Launcher rule context.
        tc: Execution SDK used to build the portable managed tools.
        purpose: Name of the requested command or option.

    Returns:
        SDK files, version, dotnet and runtime for the target.
    """
    if tc == None:
        fail(purpose + " requires a registered MSBuild SDK toolchain")
    if _matches_target(ctx, tc.runtime_identifier):
        return tc
    runtime = ctx.toolchains[RUNTIME_TOOLCHAIN]
    host = getattr(runtime, "sdk_host", None)
    if not host or not _matches_target(ctx, host.runtime_identifier):
        fail("%s requires an SDK matching the target OS and CPU (execution SDK runtime_identifier = %r)" % (purpose, tc.runtime_identifier))
    if host.product.sdk_version != tc.sdk_version:
        fail("%s requires the same SDK version on the execution and target platforms" % purpose)
    direct = host.runfiles_host
    runtime_host = getattr(runtime.runtime, "runfiles_host", None)
    return struct(
        dotnet = direct.dotnet,
        sdk = direct.files,
        sdk_version = host.product.sdk_version,
        runtime = runtime_host.files if runtime_host and runtime_host.dotnet == direct.dotnet else direct.files,
    )

def windows_target(ctx):
    """Check the launcher target, independently of the execution SDK."""
    return ctx.target_platform_has_constraint(ctx.attr._launcher_windows_constraint[platform_common.ConstraintValueInfo])

def windows_launcher(ctx, request, inputs, transitive, outputs = None, environment = {}):
    """Bind the target apphost to the shared Windows launch runtime.

    Args:
        ctx: Launcher rule context.
        request: Launch configuration file.
        inputs: Runfile inputs.
        transitive: Additional runfile depset.
        outputs: Default rule outputs if distinct from the launcher.
        environment: Extra test environment.

    Returns:
        Executable and launch environment providers.
    """
    runtime = ctx.toolchains[RUNTIME_TOOLCHAIN]
    host = getattr(runtime, "windows_launcher", None)
    if not host or not _matches_target(ctx, runtime.sdk_host.runtime_identifier):
        fail("Windows launchers require a matching target SDK with an apphost template and the same SDK version as the worker")
    executable = ctx.actions.declare_file(ctx.label.name + ".exe")

    # Bind paths only. The runtime tree is needed at launch, never by HostWriter.
    artifact_action(
        ctx,
        arguments = ["windows-launcher", host.template_path, executable.path, host.directory.path],
        inputs = [host.template],
        outputs = [executable],
        mnemonic = "MSBuildWindowsLauncher",
    )

    # Bazel emits an empty _main/.runfile entry for external-only trees.
    # Give the main workspace a real file for manifest-only PE launchers.
    aliases = {".rules_msbuild/" + runfile(ctx, request): request} if request.short_path.startswith("../") else {}

    # A launcher in the main repository addresses a downloaded SDK via
    # bin/external/<repo>. Mirror that relative path when the PE is run
    # inside its runfiles tree, before managed runfile resolution starts.
    if not executable.short_path.startswith("../") and host.directory.short_path.startswith("../"):
        aliases["external/" + host.directory.short_path[3:]] = host.directory
    runfiles = ctx.runfiles(files = inputs + [request, executable, host.directory], transitive_files = transitive, symlinks = aliases)
    return [
        DefaultInfo(executable = executable, files = outputs, runfiles = runfiles),
        RunEnvironmentInfo(environment = dict(environment, RULES_MSBUILD_LAUNCH_REQUEST = runfile(ctx, request))),
    ]
