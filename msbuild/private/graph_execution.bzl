"""Graph action execution dispatch: direct sandbox, BuildLauncher, and managed ArtifactTools."""

load(":defaults.bzl", "DETERMINISTIC_BUILD_ENV", "DOTNET_ISOLATED_ENV", "GraphOptionsInfo", "SINGLE_NODE_ENV")
load(":native_tools.bzl", "NATIVE_TOOLS_TYPE", "build_launcher", "unified_native_tools")
load(":paths.bzl", "TOOLCHAIN")

# Keep environment overrides out of runner state, SDK selection, Restore
# sources, user profiles and deterministic output settings on every OS.
_RESERVED = {key.upper(): True for key in list(DOTNET_ISOLATED_ENV) + list(DETERMINISTIC_BUILD_ENV) + [
    "HOME",
    "USERPROFILE",
    "APPDATA",
    "LOCALAPPDATA",
    "PROGRAMFILES",
    "SYSTEMROOT",
    "PATH",
    "TMPDIR",
    "TMP",
    "TEMP",
    "SYSTEMTEMP",
    "LC_ALL",
    "LANGUAGE",
    "DOTNET_HOST_PATH",
    "DOTNET_CLI_HOME",
    "DOTNET_MULTILEVEL_LOOKUP",
    "DOTNET_ADDITIONAL_DEPS",
    "DOTNET_SHARED_STORE",
    "DOTNET_STARTUP_HOOKS",
    "NETCORESDKROOT",
    "NETCORESDKBUNDLEDVERSIONSPROPS",
    "NUGET_PACKAGES",
    "NUGET_HTTP_CACHE_PATH",
    "NUGET_PLUGINS_CACHE_PATH",
    "NUGET_FALLBACK_PACKAGES",
    "NUGETAUDIT",
    "PATHMAP",
    "USESHAREDCOMPILATION",
    "DETERMINISTICTIMESTAMP",
    "DETERMINISTICSOURCEPATHS",
    "SOURCE_DATE_EPOCH",
]}

def graph_environment(ctx):
    """Resolve explicit target and command-line values, with the last flag winning.

    Args:
      ctx: Graph or Restore rule context.

    Returns:
      Validated action environment entries.
    """
    result = {}
    names = {}
    entries = list(ctx.attr.env.items())
    for setting in ctx.attr._graph_env[GraphOptionsInfo].values:
        key, equals, value = setting.partition("=")
        if not equals:
            fail("--//msbuild:env expects NAME=value")
        entries.append((key, value))
    for key, value in entries:
        name = key.upper()
        if not name or name[0].isdigit() or not all([c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_" for c in name.elems()]):
            fail("Invalid graph environment name: " + key)
        if name in _RESERVED or name.startswith(("RULES_MSBUILD_", "MSBUILD", "RESTORE", "_BAZEL", "DOTNET_ROOT", "LC_")):
            fail("Reserved graph environment name: " + key)
        if name in names and names[name] != key:
            fail("Inconsistent graph environment name casing: " + key)
        names[name] = key
        result[key] = value
    return result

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

def _released_args(ctx, request, staging):
    # The pinned v0.1.1 BuildLauncher uses positional parameters.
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

    if exec_spec.graph_args:
        action_env["RULES_MSBUILD_GRAPH_ARGS"] = json.encode(exec_spec.graph_args)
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
    """Run a staged graph or Restore action via native or managed dispatch.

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

    prepared_restore = not (shared or cached) and (prepare or args["prepared"] != None)
    if prepared_restore:
        # Bazel keys the SDK payload for both producer and consumer.
        action_env["RULES_MSBUILD_GRAPH_TRUSTED_SDK"] = "1"
    if shared or cached:
        action_env["RULES_MSBUILD_PARTITION_RESTORE"] = "create" if prepare else "apply"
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
    unified = unified_native_tools(ctx)
    if unified or not native_launcher or prepared_restore:
        if exec_spec.graph_args:
            args["args"] = exec_spec.graph_args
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
        if unified:
            ctx.actions.run(executable = native_launcher, toolchain = NATIVE_TOOLS_TYPE, arguments = ["graph", request.path], **action)
        else:
            action["tools"] = depset([tc.runner], transitive = [exec_spec.tools, tc.runner_support, tc.runtime])
            ctx.actions.run(executable = tc.dotnet, toolchain = TOOLCHAIN, arguments = [tc.runner.path, "graph", request.path], **action)
        return

    # The released launcher supports ordinary and partitioned builds. For
    # in-process publication GraphBuild owns the stable staging directory.
    if exec_spec.graph_args:
        action_env["RULES_MSBUILD_GRAPH_ARGS"] = json.encode(exec_spec.graph_args)
    params = _released_args(ctx, args, staging)
    params.set_param_file_format("multiline")
    params.use_param_file("@%s", use_always = True)
    if not prepare and args["target"] != "DesignTimeBuild":
        action_env["RULES_MSBUILD_RELEASED_GRAPH_OUTPUT"] = args["output"]
    ctx.actions.run(executable = native_launcher, toolchain = NATIVE_TOOLS_TYPE, arguments = ["graph", params], **action)
