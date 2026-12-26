"""Graph action execution dispatch: direct sandbox, BuildLauncher, shell, and Bubblewrap."""

load(":defaults.bzl", "DOTNET_ISOLATED_ENV", "DotnetProcessorCountSettingInfo", "NugetXmldocModeSettingInfo", "SINGLE_NODE_ENV", "shell_env_exports", "windows_dotnet_shell_prelude")
load(":native_tools.bzl", "build_launcher", "unified_native_tools")
load(":shell_launcher.bzl", "SHELL_TOOLCHAIN")

def _shell_args(ctx, request):
    # Only the pinned v0.1.1 BuildLauncher and the Bash fallback use this wire format.
    args = ctx.actions.args()
    args.add_all([
        request["dotnet"],
        request["runner"],
        request["output"],
        request["contract"],
        request["target"],
        "1" if request["sandbox"] else "0",
        request["sandbox"] or "-",
        "prepare" if request["prepare"] else "action",
        request["prepared"] or "-",
        "1" if request["profile"] else "0",
        "1" if request["retain"] else "0",
        request["plan"] or "-",
    ])
    for item in request["inputs"]:
        args.add_all([item["source"], item["destination"]])
    return args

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
    if ctx.attr.profile_build:
        action_env["RULES_MSBUILD_GRAPH_PROFILE"] = "1"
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

def run_staged_graph(ctx, tc, args, action_inputs, outputs, unused, action_env, resources, linux_stable_paths, prepare, shared, cached, scope):
    """Run a staged graph or Restore action via BuildLauncher, shell, or Bubblewrap.

    Args:
      ctx: Graph rule context.
      tc: Execution SDK toolchain.
      args: Named graph request and staging inputs.
      action_inputs: Action input depset.
      outputs: Declared output file/directory list.
      unused: Optional unused_inputs_list file.
      action_env: Base action environment dict.
      resources: Bazel resource_set callback.
      linux_stable_paths: Whether Bubblewrap stable paths are active.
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
    if shared or cached:
        action_env["RULES_MSBUILD_PARTITION_RESTORE"] = "create" if prepare else "apply"
    action_env["rules_msbuild_platform"] = "windows" if tc.is_windows else "posix"
    action = dict(
        resource_set = resources if linux_stable_paths or ctx.attr.partition_contracts or shared or cached else None,
        inputs = action_inputs,
        tools = [tc.dotnet],
        outputs = outputs,
        env = action_env,
        execution_requirements = {"block-network": "1"},
        mnemonic = "MSBuildGraphRestore" if prepare else "MSBuildGraph",
    )
    native_launcher = build_launcher(ctx)
    if unused:
        action["unused_inputs_list"] = unused

    if native_launcher and unified_native_tools(ctx):
        request = ctx.actions.declare_file(ctx.label.name + ".graph-request.json")
        args.update({
            "partitionRestore": action_env.pop("RULES_MSBUILD_PARTITION_RESTORE", None),
            "singleNode": action_env.pop(SINGLE_NODE_ENV, None) == "1",
            "scopedRestore": action_env.pop("RULES_MSBUILD_SCOPED_RESTORE", None) == "1",
        })
        ctx.actions.write(request, json.encode(args))
        action["inputs"] = depset([request], transitive = [action_inputs])
        ctx.actions.run(executable = native_launcher, arguments = ["graph", request.path], **action)
        return

    params = _shell_args(ctx, args)
    if native_launcher or linux_stable_paths:
        # Keep large source lists below Linux ARG_MAX.
        params.set_param_file_format("multiline")
        params.use_param_file("@%s", use_always = True)
    if native_launcher and not linux_stable_paths:
        ctx.actions.run(executable = native_launcher, arguments = ["graph", params], **action)
        return

    launcher = ctx.actions.declare_file(ctx.label.name + ".build.sh")
    ctx.actions.expand_template(
        template = ctx.file._staged_graph_template,
        output = launcher,
        substitutions = {
            "@@DOTNET_ISOLATED_ENV@@": shell_env_exports(DOTNET_ISOLATED_ENV),
            "@@WINDOWS_DOTNET_PRELUDE@@": windows_dotnet_shell_prelude(set_dotnet_root = True),
        },
        is_executable = True,
    )
    if unused:
        # run_shell does not accept unused_inputs_list.
        shell = ctx.toolchains[SHELL_TOOLCHAIN]
        if shell and shell.path:
            action["inputs"] = depset([launcher], transitive = [action_inputs])
            ctx.actions.run(executable = shell.path, arguments = [launcher.path, params], **action)
        elif tc.is_windows:
            fail("Windows graph builds with unused_inputs_list require native helpers or a configured shell toolchain (BAZEL_SH)")
        else:
            ctx.actions.run(executable = launcher, arguments = [params], **action)
    else:
        action["inputs"] = depset([launcher], transitive = [action_inputs])
        ctx.actions.run_shell(command = 'exec bash "$@"', arguments = [launcher.path, params], **action)
