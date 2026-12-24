"""Graph action execution dispatch: direct sandbox, and shell."""

load(":defaults.bzl", "DOTNET_ISOLATED_ENV", "DotnetProcessorCountSettingInfo", "NugetXmldocModeSettingInfo", "shell_env_exports")

load(":shell_launcher.bzl", "SHELL_TOOLCHAIN")

_STAGED_GRAPH_COMMAND = """set -eu
    dotnet="$PWD/$1"; runner="$PWD/$2"; output="$PWD/$3"; contract="$PWD/$4"; target="$5"; mode="$8"; prepared="$9"; retain="${11}"
    if test "$prepared" != -; then prepared="$PWD/$prepared"; fi
    plan="${12}"
    if test "$plan" != -; then plan="$PWD/$plan"; fi
    shift 12
    scratch=$(mktemp -d)
    staging=""
    trap 'rm -rf "$scratch"; if test -n "$staging"; then rm -rf "$staging"; fi' EXIT
    if test "$mode" = action && test "$target" != DesignTimeBuild; then
        # Keep private staging on the output volume for same-volume publication.
        mkdir -p "$output"
        staging=$(mktemp -d "$output/.stage.XXXXXXXX")
    fi
    if test "${RULES_MSBUILD_PARTITION_RESTORE:-}" = create; then staging="$scratch/restore"; fi
    build_root="${staging:-$output}"
    workspace="$build_root/workspace"
    mkdir -p "$workspace"
    while test "$#" -gt 0; do
        source="$PWD/$1"; relative="$2"; shift 2
        test ! -e "$workspace/$relative"
        # Most adjacent sources share a parent. Avoid forking dirname and
        # mkdir for each individual file.
        case "$relative" in
            */*) parent="$workspace/${relative%/*}"; test -d "$parent" || mkdir -p "$parent" ;;
        esac
        if test "$source" = "$PWD/"; then
            : > "$workspace/$relative"
        elif test -d "$source"; then
            mkdir -p "$workspace/$relative"
            cp -pRL "$source/." "$workspace/$relative/"
        else
            cp -pL "$source" "$workspace/$relative"
        fi
    done
    export DOTNET_ROOT="$(dirname "$dotnet")" DOTNET_CLI_HOME="$scratch" HOME="$scratch"
    if test "${RULES_MSBUILD_GRAPH_SINGLE_NODE:-}" = 1; then export TMPDIR="$scratch"; fi
    export PATH="$DOTNET_ROOT:/usr/bin:/bin"
    __DOTNET_ISOLATED_ENV__
    native_path() {
        if test "$1" = -; then echo -; return; fi
        case "$rules_msbuild_platform" in
            windows) cygpath -am "$1" ;;
            *) printf '%s\\n' "$1" ;;
        esac
    }
    case "$rules_msbuild_platform" in
        windows)
            export MSYS2_ARG_CONV_EXCL='*'
            native_scratch="$(native_path "$scratch")"
            mkdir -p "$scratch/appdata" "$scratch/localappdata" "$scratch/programfiles" "$scratch/programfiles-x86"
            export DOTNET_ROOT="$(native_path "$(dirname "$dotnet")")"
            export DOTNET_CLI_HOME="$native_scratch" HOME="$native_scratch"
            export USERPROFILE="$native_scratch" APPDATA="$native_scratch/appdata" LOCALAPPDATA="$native_scratch/localappdata"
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
    }
    if test "$mode" = prepare && test "${RULES_MSBUILD_PARTITION_RESTORE:-}" != create; then
        run_dotnet exec "$runner/GraphBuild.dll" prepare "$workspace" "$contract" "$scratch/report.json" "$output/prepared"
        rm -rf "$workspace"
        exit 0
    elif test "$prepared" != - && test "${RULES_MSBUILD_PARTITION_RESTORE:-}" != apply; then
        export RULES_MSBUILD_GRAPH_PREPARED_RESTORE="$prepared/prepared"
    fi
    if test "${RULES_MSBUILD_PARTITION_RESTORE:-}" = create; then
        run_dotnet exec "$runner/GraphBuild.dll" partition-restore "$workspace" "$contract" "$scratch/report.json" "$output"
        exit 0
    elif test "${RULES_MSBUILD_PARTITION_RESTORE:-}" = apply; then
        export RULES_MSBUILD_PARTITION_ASSETS="$prepared"
    fi
    # Ordinary builds publish in-process after MSBuild releases the workspace.
    set --
    if test -n "$staging"; then set -- --publish "$(native_path "$output")" "$retain" "$(native_path "$plan")"; fi
    run_dotnet exec "$(native_path "$runner/GraphBuild.dll")" action "$(native_path "$workspace")" "$(native_path "$contract")" "$(native_path "$build_root/report.json")" "$target" "$@"
    """.replace("__DOTNET_ISOLATED_ENV__", shell_env_exports(DOTNET_ISOLATED_ENV))

def run_direct_graph(ctx, tc, runner, contract, root, artifacts, selection, matching_sdk, prepared, action_inputs, outputs, unused, action_env, resources, shared, cached, restore_root):
    """Run GraphBuild directly inside a local Bazel symlink sandbox.

    Args:
      ctx: Graph rule context.
      tc: Execution SDK toolchain.
      runner: GraphBuild runner directory artifact.
      contract: Selected graph contract file.
      root: Output directory root path.
      artifacts: Split artifact layout struct.
      selection: Partition project selection struct.
      matching_sdk: Whether runner and execution SDK match.
      prepared: Optional prepared Restore provider.
      action_inputs: Action input depset.
      outputs: Declared output file/directory list.
      unused: Optional unused_inputs_list file.
      action_env: Base action environment dict.
      resources: Bazel resource_set callback.
      shared: Whether package-free share_restore is enabled.
      cached: Whether locked cache_restore is enabled.
      restore_root: Path to prepared Restore assets, or "-".
    """
    if not selection or not matching_sdk or not artifacts or ctx.attr.source_root or ctx.attr.debug_source_root or ctx.attr.target != "Build":
        fail("sandbox_inputs requires an ordinary local partitioned Build with split outputs and the matching SDK")
    if cached and not getattr(prepared, "scope", None):
        fail("sandbox_inputs with cache_restore requires synchronized per-project Restore outputs")
    if shared or cached:
        action_env["RULES_MSBUILD_PARTITION_ASSETS"] = restore_root

    # A direct action has no shell environment. Let Bazel key an
    # explicit .NET CPU budget without importing other host settings.
    processors = (
        ctx.attr._dotnet_processor_count_setting[DotnetProcessorCountSettingInfo].value or
        ctx.configuration.default_shell_env.get("DOTNET_PROCESSOR_COUNT")
    )
    if processors:
        action_env["DOTNET_PROCESSOR_COUNT"] = processors
    direct = ctx.actions.args()
    direct.add_all(["exec", runner.path + "/GraphBuild.dll", "sandbox-action", tc.dotnet.dirname, contract.path, root, artifacts.plan.path])

    # The contract already names all source files. Only generated boundary
    # references have a different physical path in the execroot.
    for destination, artifact in selection.compiler_inputs.items():
        direct.add_all([artifact.path, destination])
    action_env.update(DOTNET_ISOLATED_ENV)
    ctx.actions.run(
        executable = tc.dotnet,
        arguments = [direct],
        inputs = action_inputs,
        outputs = outputs,
        unused_inputs_list = unused,
        env = action_env,
        resource_set = resources,
        execution_requirements = {"no-remote-exec": "1", "block-network": "1"},
        mnemonic = "MSBuildGraph",
    )

def run_staged_graph(ctx, tc, args, action_inputs, outputs, unused, action_env, resources, prepare, shared, cached, scope):
    """Run a staged graph or Restore action via the shell.

    Args:
      ctx: Graph rule context.
      tc: Execution SDK toolchain.
      args: Staging argument list for the runner.
      action_inputs: Action input depset.
      outputs: Declared output file/directory list.
      unused: Optional unused_inputs_list file.
      action_env: Base action environment dict.
      resources: Bazel resource_set callback.
      prepare: True for Restore preparation, False for Build/Pack/Publish.
      shared: Whether package-free share_restore is enabled.
      cached: Whether locked cache_restore is enabled.
      scope: Optional scoped Restore output layout struct.
    """
    if scope and cached:
        action_env["RULES_MSBUILD_SCOPED_RESTORE"] = "1"

        # NuGet can skip XML documentation before it reaches the package tree.
        xmldoc_mode = (
            ctx.attr._nuget_xmldoc_mode_setting[NugetXmldocModeSettingInfo].value or
            ctx.configuration.default_shell_env.get("NUGET_XMLDOC_MODE")
        )
        if xmldoc_mode == "skip":
            action_env["NUGET_XMLDOC_MODE"] = "skip"
    prepared_restore = not (shared or cached) and (prepare or ctx.attr.restore != None)
    if prepared_restore:
        # Bazel keys the SDK payload for both producer and consumer.
        action_env["RULES_MSBUILD_GRAPH_TRUSTED_SDK"] = "1"
    if shared or cached:
        action_env["RULES_MSBUILD_PARTITION_RESTORE"] = "create" if prepare else "apply"
    action_env["rules_msbuild_platform"] = "windows" if tc.is_windows else "posix"
    command = _STAGED_GRAPH_COMMAND
    action = dict(
        resource_set = resources if prepare or ctx.attr.restore or ctx.attr.partition_contracts or shared or cached else None,
        inputs = action_inputs,
        tools = [tc.dotnet],
        outputs = outputs,
        arguments = [args],
        env = action_env,
        execution_requirements = {"block-network": "1"},
        mnemonic = "MSBuildGraphRestore" if prepare else "MSBuildGraph",
    )
    if not tc.is_windows:
        args.set_param_file_format("multiline")
        args.use_param_file("@%s", use_always = True)
    if not tc.is_windows:
        # External runtime graphs exceed Linux ARG_MAX. Expand in Bash
        # before staging so only individual file paths reach execve.
        command = """set -eu
    mapfile -t params < "${1#@}"
    set -- "${params[@]}"
    unset params
""" + command

    ctx.actions.run_shell(command = command, **action)
