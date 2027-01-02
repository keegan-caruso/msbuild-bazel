"""Execution tools shared by bootstrap, graph and artifact actions."""

load(":defaults.bzl", "ACTION_ENV")
load(":paths.bzl", "RUNTIME_TOOLCHAIN", "TOOLCHAIN", "runfile")

visibility(["//msbuild"])

ARTIFACT_TOOLCHAINS = [TOOLCHAIN]
LAUNCH_TOOLCHAINS = ARTIFACT_TOOLCHAINS + [RUNTIME_TOOLCHAIN]

# Even a custom application host needs the SDK's PE template and shared
# launcher runtime on Windows. Keep this dependency off POSIX custom hosts.
def _pe_toolchain(ctx):
    return [ctx.toolchains[RUNTIME_TOOLCHAIN]]

pe_toolchain = rule(implementation = _pe_toolchain, toolchains = [RUNTIME_TOOLCHAIN])

def artifact_action(ctx, **kwargs):
    """Run ArtifactTools on the resolved execution SDK.

    Args:
        ctx: Rule context.
        **kwargs: Arguments for managed_action.
    """
    managed_action(ctx, ctx.toolchains[TOOLCHAIN], TOOLCHAIN, **kwargs)

def managed_action(ctx, sdk, toolchain, arguments, inputs, transitive = [], extra_tools = depset(), env = {}, **kwargs):
    """Run a managed tool with its own declared runtime closure.

    Args:
        ctx: Rule context.
        sdk: Host and selected managed runner.
        toolchain: Resolving toolchain type or None for a controller.
        arguments: Command and parameters.
        inputs: Direct request and data files.
        transitive: Additional input depsets.
        extra_tools: Additional execution-platform tools invoked by the runner.
        env: Additional action-specific environment variables.
        **kwargs: Remaining ctx.actions.run options.
    """
    ctx.actions.run(
        executable = sdk.dotnet,
        toolchain = toolchain,
        env = env | ACTION_ENV,
        tools = depset([sdk.runner], transitive = [sdk.runtime, sdk.runner_support, extra_tools]),
        arguments = [sdk.runner.path] + arguments,
        inputs = depset(inputs, transitive = transitive),
        **kwargs,
    )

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

def validate_adapter(ctx, host):
    """Require a dotnet adapter matching the launcher target when its RID is known.

    Args:
        ctx: Launcher rule context.
        host: Runtime hosting the adapter.
    """
    if host.launch_mode != "dotnet":
        fail("adapter_host must be a dotnet runtime host")
    if host.runtime_identifier and not _matches_target(ctx, host.runtime_identifier):
        fail("Managed MTP/VSTest adapter requires a runtime matching the target OS and CPU")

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
    runtime_host = runtime.runtime.runfiles_host
    return struct(
        dotnet = direct.dotnet,
        sdk = direct.files,
        sdk_version = host.product.sdk_version,
        runtime = runtime_host.files if runtime_host and runtime_host.dotnet == direct.dotnet else direct.files,
    )

def windows_target(ctx):
    """Check the launcher target, independently of the execution SDK."""
    return ctx.target_platform_has_constraint(ctx.attr._launcher_windows_constraint[platform_common.ConstraintValueInfo])

def windows_launcher(ctx, request, inputs, transitive, outputs = None, environment = {}, adapter = None):
    """Bind the target apphost to the shared Windows launch runtime.

    Args:
        ctx: Launcher rule context.
        request: Launch configuration file.
        inputs: Runfile inputs.
        transitive: Additional runfile depset.
        outputs: Default rule outputs if distinct from the launcher.
        environment: Extra test environment.
        adapter: Explicit Windows SDK launcher runtime, if requested.

    Returns:
        Executable and launch environment providers.
    """
    host = adapter
    if not host:
        runtime = ctx.attr.pe_toolchain[platform_common.ToolchainInfo] if hasattr(ctx.attr, "pe_toolchain") else ctx.toolchains[RUNTIME_TOOLCHAIN]
        host = getattr(runtime, "windows_launcher", None)
    if not host or not _matches_target(ctx, host.runtime_identifier):
        fail("Windows launchers require a matching target SDK with an apphost template and the same SDK version as the worker")
    if ctx.label.name.rsplit("/", 1)[-1].lower() in ["dotnet", "artifacttools"]:
        fail("Windows launcher basename is reserved for the CLI: " + ctx.label.name)
    executable = ctx.actions.declare_file(ctx.label.name + ".exe")

    # From bin/external/<repo>, reaching the main repo walks one level
    # above the runfiles root. Bind a sibling link that works in both trees.
    directory = host.directory
    if executable.short_path.startswith("../") and not directory.short_path.startswith("../"):
        directory = ctx.actions.declare_directory(ctx.label.name + ".launcher-runtime")
        ctx.actions.symlink(output = directory, target_file = host.directory)

    # Bind paths only. The runtime tree is needed at launch, never by HostWriter.
    artifact_action(
        ctx,
        arguments = ["windows-launcher", host.template_path, executable.path, directory.path],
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
    runfiles = ctx.runfiles(files = inputs + [request, executable, directory], transitive_files = transitive, symlinks = aliases)
    return [
        DefaultInfo(executable = executable, files = outputs, runfiles = runfiles),
        RunEnvironmentInfo(environment = dict(environment, RULES_MSBUILD_LAUNCH_REQUEST = runfile(ctx, request))),
    ]
