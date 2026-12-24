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
    return ctx.toolchains[_RESTRICTED_IPC_TOOLCHAIN] != None or ctx.configuration.default_shell_env.get(SINGLE_NODE_ENV) == "1"

def graph_resources(_os_name, _input_size):
    """Reserve one CPU and one GiB per MSBuild node for local scheduling."""
    return {"cpu": 4, "memory": 4096}

SandboxInputsSettingInfo = provider("Whether automatic direct Bazel sandbox reads are enabled.", fields = ["enabled"])

def _sandbox_inputs_setting(ctx):
    return [SandboxInputsSettingInfo(enabled = ctx.build_setting_value)]

sandbox_inputs_setting = rule(
    implementation = _sandbox_inputs_setting,
    attrs = {"scope": attr.string(default = "universal")},
    build_setting = config.bool(flag = True),
)

def single_node_resources(_os_name, _input_size):
    """Reserve resources for one in-process MSBuild node."""
    return {"cpu": 1, "memory": 1024}
