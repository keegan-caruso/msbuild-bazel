"""Graph action execution dispatch: direct sandbox and managed ArtifactTools."""

load(":artifact_tools.bzl", "artifact_action")
load(":defaults.bzl", "DETERMINISTIC_BUILD_ENV", "DOTNET_ISOLATED_ENV", "GraphOptionsInfo", "SINGLE_NODE_ENV")
load(":paths.bzl", "TOOLCHAIN")
load(":sdk_identity.bzl", "RunnerSdkInfo")

visibility(["//msbuild", "//msbuild/testing"])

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

def _input_json(item):
    source = item["source"]
    return json.encode({"source": source.path if type(source) == "File" else source, "destination": item["destination"]})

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
    action_inputs = exec_spec.inputs
    outputs = exec_spec.outputs
    unused = exec_spec.unused
    action_env = exec_spec.env | DETERMINISTIC_BUILD_ENV
    resources = exec_spec.resources
    if RunnerSdkInfo not in ctx.attr.runner:
        fail("sandbox_inputs requires a graph runner providing RunnerSdkInfo")
    restore_root = plan.restore_root
    if not selection or not matching_sdk or not artifacts or ctx.attr.source_root or ctx.attr.debug_source_root or ctx.attr.target != "Build":
        fail("sandbox_inputs requires an ordinary local partitioned Build with split outputs and the matching SDK")
    if plan.restore_mode in ("partition_shared", "partition_cached"):
        action_env["RULES_MSBUILD_PARTITION_ASSETS"] = restore_root

    if exec_spec.graph_args:
        action_env["RULES_MSBUILD_GRAPH_ARGS"] = json.encode(exec_spec.graph_args)
    direct = ctx.actions.args()
    direct.add("exec")
    direct.add_all([runner], format_each = "%s/GraphBuild.dll", expand_directories = False)
    direct.add_all(["sandbox-action", tc.dotnet.dirname or ".", contract, root, artifacts.plan], expand_directories = False)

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
    """Run a staged graph or Restore action using a deferred JSON request.

    Args:
      ctx: Graph rule context.
      plan: Resolved Restore inputs and project selection.
      exec_spec: Toolchain, arguments, action inputs, outputs and execution settings.
    """
    args = exec_spec.args
    action_env = exec_spec.env | DETERMINISTIC_BUILD_ENV
    prepare = exec_spec.prepare
    partitioned = plan.restore_mode in ("partition_shared", "partition_cached")
    prepared_restore = plan.restore_mode == "prepared"
    if prepared_restore:
        # Bazel keys the SDK payload for both producer and consumer.
        action_env["RULES_MSBUILD_GRAPH_TRUSTED_SDK"] = "1"

    if exec_spec.graph_args:
        args["args"] = exec_spec.graph_args
    args.update({
        "partitionRestore": ("create" if prepare else "apply") if partitioned else None,
        "singleNode": action_env.pop(SINGLE_NODE_ENV, None) == "1",
        "scopedRestore": bool(plan.scope and plan.restore_mode == "partition_cached"),
    })

    deferred = [rows for rows in [exec_spec.source_staging, exec_spec.package_staging] if rows != None]
    if getattr(plan.selection, "group", None) and plan.selection.has_external:
        deferred.append(plan.selection.compiler_staging)
    staging = depset(transitive = deferred) if deferred else None

    request = ctx.actions.declare_file(ctx.label.name + ".graph-request.json")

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

    artifact_action(
        ctx,
        arguments = ["graph", request.path],
        inputs = [request],
        transitive = [exec_spec.inputs],
        extra_tools = exec_spec.tools,
        outputs = exec_spec.outputs,
        env = action_env,
        unused_inputs_list = exec_spec.unused,
        resource_set = exec_spec.resources if prepared_restore or ctx.attr.partition_contracts or partitioned else None,
        execution_requirements = {"block-network": "1"},
        mnemonic = "MSBuildGraphRestore" if prepare else "MSBuildGraph",
    )
