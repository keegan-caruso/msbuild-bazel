"""Graph action execution dispatch: direct sandbox, BuildLauncher, and shell."""

load(":defaults.bzl", "DETERMINISTIC_BUILD_ENV", "DOTNET_ISOLATED_ENV", "DotnetProcessorCountSettingInfo", "NugetXmldocModeSettingInfo", "SINGLE_NODE_ENV", "shell_env_exports", "windows_dotnet_shell_prelude")
load(":native_tools.bzl", "NATIVE_TOOLS_TYPE", "build_launcher", "unified_native_tools")
load(":paths.bzl", "TOOLCHAIN")

def _staging_arguments(row):
    source, destination = row
    return [source.path if source else "", destination]

def _staging_json(row):
    source, destination = row
    return json.encode({"source": source.path if source else "", "destination": destination})

def _input_source(item):
    source = item["source"]
    return source.path if type(source) == "File" else source

def _input_arguments(item):
    return [_input_source(item), item["destination"]]

def _input_json(item):
    return json.encode({"source": _input_source(item), "destination": item["destination"]})

def _shell_args(ctx, request, staging):
    # Only the pinned v0.1.1 BuildLauncher and the Bash fallback use this wire format.
    args = ctx.actions.args()
    args.add_all([
        request["dotnet"],
        request["runner"],
        request["output"],
        request["contract"],
        request["target"],
        "0",  # Reserved by the v0.1.1 launcher.
        "-",
        "prepare" if request["prepare"] else "action",
        request["prepared"] or "-",
        "0",  # Reserved by the v0.1.1 launcher.
        "1" if request["retain"] else "0",
        request["plan"] or "-",
    ])
    args.add_all(request["inputs"], map_each = _input_arguments, expand_directories = False)
    if staging != None:
        args.add_all(staging, map_each = _staging_arguments, expand_directories = False)
    return args

def run_direct_graph(ctx, plan, exec_spec):
    """Run GraphBuild directly inside a local Bazel symlink sandbox.

    Args:
      ctx: Graph rule context.
      plan: Resolved Restore inputs and project selection.
      exec_spec: Toolchain, arguments, action inputs, outputs and execution settings.
    """
    tc = exec_spec.tc
    runner = exec_spec.runner
    contract = plan.contract
    root = exec_spec.root
    artifacts = exec_spec.artifacts
    selection = plan.selection
    matching_sdk = exec_spec.matching_sdk
    prepared = plan.prepared
    action_inputs = exec_spec.inputs
    outputs = exec_spec.outputs
    unused = exec_spec.unused
    action_env = exec_spec.env | DETERMINISTIC_BUILD_ENV
    resources = exec_spec.resources
    shared = plan.shared
    cached = plan.cached
    restore_root = plan.restore_root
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
    direct.add("exec")
    direct.add_all([runner], format_each = "%s/GraphBuild.dll", expand_directories = False)
    direct.add_all(["sandbox-action", tc.dotnet.dirname, contract, root, artifacts.plan], expand_directories = False)

    # Only generated compile inputs and boundary references differ from
    # their logical paths in the synchronized contract.
    direct.add_all(exec_spec.remapped, map_each = _staging_arguments, expand_directories = False)
    direct.add_all([(file, destination) for destination, file in selection.compiler_inputs.items()], map_each = _staging_arguments, expand_directories = False)
    if getattr(selection, "group", None):
        direct.add_all(selection.compiler_staging, map_each = _staging_arguments, expand_directories = False)
    action_env.update(DOTNET_ISOLATED_ENV)
    ctx.actions.run(
        executable = tc.dotnet,
        toolchain = TOOLCHAIN,
        tools = exec_spec.tools,
        arguments = [direct],
        inputs = action_inputs,
        outputs = outputs,
        unused_inputs_list = unused,
        env = action_env,
        resource_set = resources,
        execution_requirements = {"no-remote-exec": "1", "block-network": "1"},
        mnemonic = "MSBuildGraph",
    )

def run_staged_graph(ctx, plan, exec_spec):
    """Run a staged graph or Restore action via BuildLauncher or shell.

    Args:
      ctx: Graph rule context.
      plan: Resolved Restore inputs and project selection.
      exec_spec: Toolchain, arguments, action inputs, outputs and execution settings.
    """
    tc = exec_spec.tc
    args = exec_spec.args
    action_inputs = exec_spec.inputs
    outputs = exec_spec.outputs
    unused = exec_spec.unused
    action_env = exec_spec.env | DETERMINISTIC_BUILD_ENV
    resources = exec_spec.resources
    prepare = exec_spec.prepare
    shared = plan.shared
    cached = plan.cached
    scope = plan.scope
    if scope and cached:
        action_env["RULES_MSBUILD_SCOPED_RESTORE"] = "1"

        # NuGet can skip XML documentation before it reaches the package tree.
        xmldoc_mode = (
            ctx.attr._nuget_xmldoc_mode_setting[NugetXmldocModeSettingInfo].value or
            ctx.configuration.default_shell_env.get("NUGET_XMLDOC_MODE")
        )
        if xmldoc_mode == "skip":
            action_env["NUGET_XMLDOC_MODE"] = "skip"
    prepared_restore = not (shared or cached) and (prepare or args["prepared"] != None)
    if prepared_restore:
        # Bazel keys the SDK payload for both producer and consumer.
        action_env["RULES_MSBUILD_GRAPH_TRUSTED_SDK"] = "1"
    if shared or cached:
        action_env["RULES_MSBUILD_PARTITION_RESTORE"] = "create" if prepare else "apply"
    action_env["rules_msbuild_platform"] = "windows" if tc.is_windows else "posix"
    action = dict(
        resource_set = resources if prepare or args["prepared"] or ctx.attr.partition_contracts or shared or cached else None,
        inputs = action_inputs,
        tools = exec_spec.tools,
        outputs = outputs,
        env = action_env,
        execution_requirements = {"block-network": "1"},
        mnemonic = "MSBuildGraphRestore" if prepare else "MSBuildGraph",
    )
    native_launcher = build_launcher(ctx)
    if unused:
        action["unused_inputs_list"] = unused

    deferred = [rows for rows in [exec_spec.source_staging, exec_spec.package_staging] if rows != None]
    if getattr(plan.selection, "group", None) and plan.selection.has_external:
        deferred.append(plan.selection.compiler_staging)
    staging = depset(transitive = deferred) if deferred else None
    if native_launcher and unified_native_tools(ctx):
        request = ctx.actions.declare_file(ctx.label.name + ".graph-request.json")
        args.update({
            "partitionRestore": action_env.pop("RULES_MSBUILD_PARTITION_RESTORE", None),
            "singleNode": action_env.pop(SINGLE_NODE_ENV, None) == "1",
            "scopedRestore": action_env.pop("RULES_MSBUILD_SCOPED_RESTORE", None) == "1",
        })

        # Keep direct Files and transitive source/package/compiler rows in
        # Args until request expansion. Empty segments contribute no commas.
        content = ctx.actions.args()
        content.set_param_file_format("multiline")
        header = json.encode({key: value for key, value in args.items() if key != "inputs"})[:-1] + ',"inputs":['
        content.add(header)
        content.add_joined(args["inputs"], map_each = _input_json, join_with = ",", expand_directories = False)
        if staging != None:
            content.add_joined(staging, map_each = _staging_json, join_with = ",", format_joined = ",%s" if args["inputs"] else "%s", expand_directories = False)
        content.add("]}")
        ctx.actions.write(request, content)
        action["inputs"] = depset([request], transitive = [action_inputs])
        ctx.actions.run(executable = native_launcher, toolchain = NATIVE_TOOLS_TYPE, arguments = ["graph", request.path], **action)
        return

    params = _shell_args(ctx, args, staging)
    if native_launcher or not tc.is_windows:
        # Large runtime graphs can exceed ARG_MAX even with the shell fallback.
        params.set_param_file_format("multiline")
        params.use_param_file("@%s", use_always = bool(native_launcher))

    # v0.1.1 only implements partition Restore and ordinary builds.
    if native_launcher and not prepared_restore:
        # v0.1.1 owns a random staging directory. Let GraphBuild claim the
        # stable name for the duration of an in-process publication only.
        if not prepare and args["target"] != "DesignTimeBuild":
            action_env["RULES_MSBUILD_RELEASED_GRAPH_OUTPUT"] = args["output"]
        ctx.actions.run(executable = native_launcher, toolchain = NATIVE_TOOLS_TYPE, arguments = ["graph", params], **action)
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
    if unused and not tc.is_windows:
        # Execute the script by its shebang on the execution platform.
        ctx.actions.run(executable = launcher, toolchain = TOOLCHAIN, arguments = [params], **action)
    else:
        # Windows needs Bazel's execution shell. run_shell cannot prune
        # unused inputs, so keep the full input set for this fallback.
        if unused:
            action.pop("unused_inputs_list")
        action["tools"] = depset([launcher], transitive = [exec_spec.tools])
        ctx.actions.run_shell(toolchain = TOOLCHAIN, command = 'exec "${BASH:-bash}" "$@"', arguments = [launcher.path, params], **action)
