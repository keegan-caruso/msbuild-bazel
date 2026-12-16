"""Defaults qualified by the selected execution platform, never the target OS."""

STABLE_PATHS_TOOLCHAIN = "//msbuild:stable_paths_toolchain_type"
_RESTRICTED_IPC_TOOLCHAIN = "//msbuild:restricted_ipc_toolchain_type"
SINGLE_NODE_ENV = "RULES_MSBUILD_GRAPH_SINGLE_NODE"
EXECUTION_TOOLCHAINS = [
    config_common.toolchain_type(STABLE_PATHS_TOOLCHAIN, mandatory = False),
    config_common.toolchain_type(_RESTRICTED_IPC_TOOLCHAIN, mandatory = False),
]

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

def single_node_resources(_os_name, _input_size):
    """Reserve resources for one in-process MSBuild node."""
    return {"cpu": 1, "memory": 1024}
