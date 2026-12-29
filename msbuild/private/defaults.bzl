"""Defaults qualified by the selected execution platform, never the target OS."""

STABLE_PATHS_TOOLCHAIN = Label("//msbuild:stable_paths_toolchain_type")
_RESTRICTED_IPC_TOOLCHAIN = Label("//msbuild:restricted_ipc_toolchain_type")
SINGLE_NODE_ENV = "RULES_MSBUILD_GRAPH_SINGLE_NODE"
DETERMINISTIC_BUILD_ENV = {"Deterministic": "true", "LANG": "C.UTF-8", "TZ": "UTC"}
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

def windows_dotnet_shell_prelude(set_dotnet_root = False):
    """Return shared Bash helpers for isolated Windows/POSIX dotnet execution.

    Expects `rules_msbuild_platform`, `dotnet`, and `scratch` to be set.
    Defines `native_path`, `native_scratch`, and `run_dotnet`.

    Args:
        set_dotnet_root: Also override DOTNET_ROOT, DOTNET_CLI_HOME, and HOME on Windows.

    Returns:
        A shell script fragment.
    """
    dotnet_root_exports = """export DOTNET_ROOT="$(native_path "$(dirname "$dotnet")")"
            export DOTNET_CLI_HOME="$native_scratch" HOME="$native_scratch"
            """ if set_dotnet_root else ""
    return """native_path() {
        if test "$1" = -; then echo -; return; fi
        case "$rules_msbuild_platform" in
            windows) cygpath -am "$1" ;;
            *) printf '%s\\n' "$1" ;;
        esac
    }
    case "$rules_msbuild_platform" in windows) export MSYS2_ARG_CONV_EXCL='*' ;; esac
    native_scratch="$(native_path "$scratch")"
    case "$rules_msbuild_platform" in
        windows)
            mkdir -p "$scratch/appdata" "$scratch/localappdata" "$scratch/programfiles" "$scratch/programfiles-x86"
            __DOTNET_ROOT_EXPORTS__export USERPROFILE="$native_scratch" APPDATA="$native_scratch/appdata" LOCALAPPDATA="$native_scratch/localappdata"
            export TEMP="$native_scratch" TMP="$native_scratch" SystemTemp="$native_scratch"
            export NUGET_PACKAGES="$native_scratch/packages"
            # NuGet constructs machine-wide settings even with an explicit config.
            export PROGRAMFILES="$native_scratch/programfiles"
            ;;
    esac
    run_dotnet() {
        case "$rules_msbuild_platform" in
            windows) env "PROGRAMFILES(X86)=$native_scratch/programfiles-x86" "$dotnet" "$@" ;;
            *) "$dotnet" "$@" ;;
        esac
    }""".replace("__DOTNET_ROOT_EXPORTS__", dotnet_root_exports)

def _capability(_ctx):
    return [platform_common.ToolchainInfo(qualified_linux_bwrap = True)]

stable_paths_capability = rule(implementation = _capability)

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
SyncProfileSettingInfo = provider("Whether ProjectSync actions record profiling.", fields = ["enabled"])

def sync_profile_env(ctx):
    """Forward the explicit environment or build setting to ProjectSync."""
    if ctx.attr._sync_profile_setting[SyncProfileSettingInfo].enabled:
        return {"RULES_MSBUILD_SYNC_PROFILE": "1"}
    return {key: value for key, value in ctx.configuration.default_shell_env.items() if key == "RULES_MSBUILD_SYNC_PROFILE"}

def _bool_setting(provider_ctor):
    def _impl(ctx):
        return [provider_ctor(enabled = ctx.build_setting_value)]

    return rule(
        implementation = _impl,
        attrs = {"scope": attr.string(default = "universal")},
        build_setting = config.bool(flag = True),
    )

def _string_setting(provider_ctor, validate = None):
    def _impl(ctx):
        value = ctx.build_setting_value
        if validate:
            validate(value)
        return [provider_ctor(value = value)]

    return rule(
        implementation = _impl,
        attrs = {"scope": attr.string(default = "universal")},
        build_setting = config.string(flag = True),
    )

def _validate_processor_count(value):
    if value and not value.isdigit():
        fail("dotnet_processor_count must be empty or a positive integer: " + value)

def _validate_xmldoc_mode(value):
    if value not in ["", "skip"]:
        fail("nuget_xmldoc_mode must be empty or 'skip': " + value)

sandbox_inputs_setting = _bool_setting(SandboxInputsSettingInfo)
single_node_setting = _bool_setting(SingleNodeSettingInfo)
dotnet_processor_count_setting = _string_setting(DotnetProcessorCountSettingInfo, _validate_processor_count)
nuget_xmldoc_mode_setting = _string_setting(NugetXmldocModeSettingInfo, _validate_xmldoc_mode)
sync_profile_setting = _bool_setting(SyncProfileSettingInfo)

def single_node_resources(_os_name, _input_size):
    """Reserve resources for one in-process MSBuild node."""
    return {"cpu": 1, "memory": 1024}
