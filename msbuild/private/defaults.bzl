"""Defaults qualified by the selected execution platform, never the target OS."""

visibility(["//msbuild", "//msbuild/testing"])

_RESTRICTED_IPC_TOOLCHAIN = Label("//msbuild:restricted_ipc_toolchain_type")
SINGLE_NODE_ENV = "RULES_MSBUILD_GRAPH_SINGLE_NODE"
ACTION_ENV = {"LANG": "C.UTF-8", "TZ": "UTC"}
DETERMINISTIC_BUILD_ENV = ACTION_ENV | {"Deterministic": "true"}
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

def _restricted_ipc(_ctx):
    return [platform_common.ToolchainInfo(single_node = True)]

restricted_ipc_capability = rule(implementation = _restricted_ipc)

def single_node(ctx):
    """Use one in-process MSBuild node on restricted executors or by request."""
    return (
        ctx.toolchains[_RESTRICTED_IPC_TOOLCHAIN] != None or
        (hasattr(ctx.attr, "_single_node_setting") and ctx.attr._single_node_setting[SingleNodeSettingInfo].enabled)
    )

def graph_resources(_os_name, _input_size):
    """Reserve one CPU and one GiB per MSBuild node for local scheduling."""
    return {"cpu": 4, "memory": 4096}

SandboxInputsSettingInfo = provider("Whether automatic direct Bazel sandbox reads are enabled.", fields = ["enabled"])
SingleNodeSettingInfo = provider("Whether MSBuild graph and sync actions are restricted to one node.", fields = ["enabled"])
GraphOptionsInfo = provider("Ordered graph option values.", fields = ["values"])

def _graph_options(ctx):
    return [GraphOptionsInfo(values = ctx.build_setting_value)]

graph_options = rule(
    implementation = _graph_options,
    attrs = {"scope": attr.string(default = "universal")},
    build_setting = config.string_list(flag = True, repeatable = True),
)

def _bool_setting(provider_ctor):
    def _impl(ctx):
        return [provider_ctor(enabled = ctx.build_setting_value)]

    return rule(
        implementation = _impl,
        attrs = {"scope": attr.string(default = "universal")},
        build_setting = config.bool(flag = True),
    )

sandbox_inputs_setting = _bool_setting(SandboxInputsSettingInfo)
single_node_setting = _bool_setting(SingleNodeSettingInfo)

def single_node_resources(_os_name, _input_size):
    """Reserve resources for one in-process MSBuild node."""
    return {"cpu": 1, "memory": 1024}
