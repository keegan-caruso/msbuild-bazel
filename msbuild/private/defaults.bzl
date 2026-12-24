"""Defaults qualified by the selected execution platform, never the target OS."""

STABLE_PATHS_TOOLCHAIN = "//msbuild:stable_paths_toolchain_type"
_RESTRICTED_IPC_TOOLCHAIN = "//msbuild:restricted_ipc_toolchain_type"
SINGLE_NODE_ENV = "RULES_MSBUILD_GRAPH_SINGLE_NODE"
DOTNET_ISOLATED_ENV = {
    "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "false",
    "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
    "DOTNET_CLI_USE_MSBUILD_SERVER": "false",
    "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "true",
    "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
    "DOTNET_NOLOGO": "1",
    "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
    "MSBUILDDISABLENODEREUSE": "1",
    "MSBUILDUSESERVER": "0",
}
EXECUTION_TOOLCHAINS = [
    config_common.toolchain_type(STABLE_PATHS_TOOLCHAIN, mandatory = False),
    config_common.toolchain_type(_RESTRICTED_IPC_TOOLCHAIN, mandatory = False),
]

def shell_env_exports(env):
    """Render static environment variables as a POSIX shell export line.

    Args:
        env: Static KEY to VALUE dictionary with shell-safe values.

    Returns:
        A single POSIX export command string.
    """
    return "export " + " ".join(["%s=%s" % (key, value) for key, value in sorted(env.items())])

def _capability(_ctx):
    return [platform_common.ToolchainInfo(qualified_linux_bwrap = True)]

stable_paths_capability = rule(implementation = _capability)

def automatic(value):
    """Encode an optional boolean for rule analysis."""
    return -1 if value == None else (1 if value else 0)

def stable_paths(ctx):
    """Return the declared capability of the selected execution platform."""
    return ctx.toolchains[STABLE_PATHS_TOOLCHAIN] != None

def _restricted_ipc(_ctx):
    return [platform_common.ToolchainInfo(single_node = True)]

restricted_ipc_capability = rule(implementation = _restricted_ipc)

def single_node(ctx):
    """Use one in-process MSBuild node on restricted executors or by request."""
    return (
        ctx.toolchains[_RESTRICTED_IPC_TOOLCHAIN] != None or
        (hasattr(ctx.attr, "_single_node_setting") and ctx.attr._single_node_setting[SingleNodeSettingInfo].enabled) or
        ctx.configuration.default_shell_env.get(SINGLE_NODE_ENV) == "1"
    )

def graph_resources(_os_name, _input_size):
    """Reserve one CPU and one GiB per MSBuild node for local scheduling."""
    return {"cpu": 4, "memory": 4096}

SandboxInputsSettingInfo = provider("Whether automatic direct Bazel sandbox reads are enabled.", fields = ["enabled"])
SingleNodeSettingInfo = provider("Whether MSBuild graph and sync actions are restricted to one node.", fields = ["enabled"])
DotnetProcessorCountSettingInfo = provider("Optional DOTNET_PROCESSOR_COUNT value for direct sandbox builds.", fields = ["value"])
NugetXmldocModeSettingInfo = provider("Optional NUGET_XMLDOC_MODE value for scoped locked Restore.", fields = ["value"])
SyncProfileSettingInfo = provider("Whether MSBuildSyncPrepare records sync profiling.", fields = ["enabled"])

def _sandbox_inputs_setting(ctx):
    return [SandboxInputsSettingInfo(enabled = ctx.build_setting_value)]

sandbox_inputs_setting = rule(
    implementation = _sandbox_inputs_setting,
    attrs = {"scope": attr.string(default = "universal")},
    build_setting = config.bool(flag = True),
)

def _single_node_setting(ctx):
    return [SingleNodeSettingInfo(enabled = ctx.build_setting_value)]

single_node_setting = rule(
    implementation = _single_node_setting,
    attrs = {"scope": attr.string(default = "universal")},
    build_setting = config.bool(flag = True),
)

def _dotnet_processor_count_setting(ctx):
    value = ctx.build_setting_value
    if value and not value.isdigit():
        fail("dotnet_processor_count must be empty or a positive integer: " + value)
    return [DotnetProcessorCountSettingInfo(value = value)]

dotnet_processor_count_setting = rule(
    implementation = _dotnet_processor_count_setting,
    attrs = {"scope": attr.string(default = "universal")},
    build_setting = config.string(flag = True),
)

def _nuget_xmldoc_mode_setting(ctx):
    value = ctx.build_setting_value
    if value not in ["", "skip"]:
        fail("nuget_xmldoc_mode must be empty or 'skip': " + value)
    return [NugetXmldocModeSettingInfo(value = value)]

nuget_xmldoc_mode_setting = rule(
    implementation = _nuget_xmldoc_mode_setting,
    attrs = {"scope": attr.string(default = "universal")},
    build_setting = config.string(flag = True),
)

def _sync_profile_setting(ctx):
    return [SyncProfileSettingInfo(enabled = ctx.build_setting_value)]

sync_profile_setting = rule(
    implementation = _sync_profile_setting,
    attrs = {"scope": attr.string(default = "universal")},
    build_setting = config.bool(flag = True),
)

def single_node_resources(_os_name, _input_size):
    """Reserve resources for one in-process MSBuild node."""
    return {"cpu": 1, "memory": 1024}
