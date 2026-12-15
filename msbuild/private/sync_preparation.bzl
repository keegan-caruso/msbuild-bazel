"""Cache synchronization only when the complete source workspace is declared."""

load(":defaults.bzl", "SINGLE_NODE_ENV", "single_node", "stable_paths")
load(":paths.bzl", "quote", "runfile")
load(":shell_launcher.bzl", "shell_launcher", "shell_runfiles", "write_shell_script")

def _qualification_resources(_os_name, _input_size):
    return {"cpu": 4, "memory": 4096}

def prepare_sync(ctx, tc, payload, manifest, bound_files, validations):
    """Create cacheable preparation and its runnable publisher.

    Args:
        ctx: Synchronization rule context.
        tc: Selected SDK toolchain.
        payload: Built ProjectSync directory.
        manifest: Producer and package bindings.
        bound_files: Producer, package and task-tool artifacts.
        validations: Package validation receipts required only by the action.

    Returns:
        DefaultInfo containing prepared declarations and their publisher.
    """
    if ctx.label.workspace_name:
        fail("Cached sync publishes in the main workspace; declare it in that workspace's root package")
    if not ctx.files.srcs:
        fail("Cached sync requires a nonempty srcs workspace snapshot")
    configured = bool(ctx.attr.resolve_references and ctx.attr.package_build and ctx.configuration.default_shell_env.get("RULES_MSBUILD_PROJECT_CACHE_URL"))
    eligible = configured and stable_paths(ctx)
    qualification_cache = eligible if ctx.attr.qualification_cache == -1 else ctx.attr.qualification_cache == 1
    if qualification_cache and not configured:
        fail("qualification_cache requires complete srcs, resolve_references, package_build, a qualified Linux execution platform and RULES_MSBUILD_PROJECT_CACHE_URL in --action_env")
    seed_cache = qualification_cache and stable_paths(ctx) if ctx.attr.seed_build_cache == -1 else ctx.attr.seed_build_cache == 1
    if seed_cache and not qualification_cache:
        fail("seed_build_cache requires eligible qualification_cache")

    # Windows isolation and the Linux qualification sandbox need materialized
    # inputs across the isolation boundary.
    direct = not (tc.is_windows or ctx.attr.windows_isolation or qualification_cache)
    if ctx.attr.infer_references and not direct:
        fail("infer_references requires direct POSIX Sync preparation")
    sources = []
    content = []
    for file in ctx.files.srcs:
        if not file.is_source or file.owner.workspace_name != ctx.label.workspace_name or file.owner.package:
            fail("sync srcs require authored files from the root Bazel package; use inputs for producers")
        path = (file.owner.package + "/" if file.owner.package else "") + file.owner.name
        if path in ["graph.generated.json", "graph.generated.bzl"]:
            fail("Exclude graph.generated.json and graph.generated.bzl from sync srcs")

        # The parameter file below keys Sync on membership. Build still
        # receives each Compile file as an ordinary content input.
        if not ctx.attr.infer_references or not path.endswith(".cs"):
            content.append(file)
        if direct:
            if path != file.path:
                fail("Expected a workspace-relative sync source: " + file.path)
        else:
            sources.append({"path": path, "file": file.path})
    stage = None
    if not direct or bound_files:
        stage = ctx.actions.declare_file(ctx.label.name + ".sync-stage.json")
        producer_trees = {file: True for target in ctx.attr.inputs | ctx.attr.build_inputs for file in target[DefaultInfo].files.to_list() if file.is_directory}
        ctx.actions.write(stage, json.encode({
            "sources": sources,
            "runfiles": [{"path": path, "file": file.path, "tree": qualification_cache or file in producer_trees} for path, file in {runfile(ctx, file): file for file in bound_files}.items()],
        }))
    prepared = ctx.actions.declare_directory(ctx.label.name + ".sync-prepared")
    flags = ["--configuration", ctx.attr.configuration]
    if ctx.attr.framework:
        flags.extend(["--framework", ctx.attr.framework])
    if ctx.attr.package_build:
        flags.append("--package-build")
    if ctx.attr.resolve_references:
        flags.append("--resolve-references")
    if ctx.attr.infer_references:
        flags.append("--infer-references")
    for path in ctx.attr.package_inputs:
        flags.extend(["--package-input", path])
    environment = {key: value for key, value in ctx.configuration.default_shell_env.items() if key == "RULES_MSBUILD_SYNC_PROFILE"}
    if single_node(ctx):
        environment[SINGLE_NODE_ENV] = "1"
    inputs = content + bound_files + [payload, manifest]
    if stage:
        inputs.append(stage)
    if ctx.file.mappings:
        inputs.append(ctx.file.mappings)
    if seed_cache or ctx.attr.windows_isolation:
        inputs.extend(ctx.files.seed_runner)
    action = dict(
        inputs = depset(inputs, transitive = [tc.sdk, validations]),
        tools = [tc.dotnet],
        outputs = [prepared],
        resource_set = _qualification_resources if ctx.attr.resolve_references else None,
        mnemonic = "MSBuildSyncPrepare",
        progress_message = "Qualifying declared MSBuild graph %s" % ctx.label,
    )
    if direct:
        # Let Bazel expand the declared file list, including on standalone
        # execution where enumerating the execroot would leak other inputs.
        paths = ctx.actions.args()
        paths.add_all(ctx.files.srcs)
        paths.set_param_file_format("multiline")
        paths.use_param_file("%s", use_always = True)
        environment.update({
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
            "DOTNET_MULTILEVEL_LOOKUP": "0",
            "DOTNET_NOLOGO": "1",
            "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
        })
        ctx.actions.run(
            executable = tc.dotnet,
            env = environment,
            arguments = [
                payload.path + "/ProjectSync.dll",
                "prepare",
                paths,
                prepared.path,
                stage.path if stage else "-",
                manifest.path,
                ctx.file.mappings.path if ctx.file.mappings else "-",
                tc.dotnet.dirname + "/sdk/" + tc.sdk_version,
            ] + ctx.attr.projects + flags,
            **action
        )
    else:
        _staged_sync(ctx, tc, payload, stage, prepared, manifest, flags, qualification_cache, seed_cache, environment, action)

    launcher = ctx.actions.declare_file(ctx.label.name)
    write_shell_script(ctx, launcher, """#!/usr/bin/env bash
set -euo pipefail
resolve_runfile %s
dotnet="$RULES_MSBUILD_RESOLVED_RUNFILE"
resolve_runfile %s
runner="$RULES_MSBUILD_NATIVE_RUNFILE"
resolve_runfile %s
prepared="$RULES_MSBUILD_NATIVE_RUNFILE"
export DOTNET_ROOT="${dotnet%%/*}"
case "$rules_msbuild_platform" in windows) export DOTNET_ROOT="$(native_path "$DOTNET_ROOT")" ;; esac
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
workspace="${BUILD_WORKSPACE_DIRECTORY:?Run with bazel run}"
case "$rules_msbuild_platform" in windows) workspace="$(native_path "$workspace")" ;; esac
exec "$dotnet" "$runner" publish "$prepared" "$workspace" "$@"
""" % (
        quote(runfile(ctx, tc.dotnet)),
        quote(runfile(ctx, payload) + "/ProjectSync.dll"),
        quote(runfile(ctx, prepared)),
    ))
    return DefaultInfo(files = depset([prepared]), executable = shell_launcher(ctx, launcher), runfiles = shell_runfiles(ctx, files = [launcher, payload, prepared, tc.dotnet], transitive_files = tc.sdk))

def _staged_sync(ctx, tc, payload, stage, prepared, manifest, flags, qualification_cache, seed_cache, environment, action):
    cache_command = ""
    if qualification_cache:
        for key in ["RULES_MSBUILD_PROJECT_CACHE_URL", "RULES_MSBUILD_PROJECT_CACHE_BEARER_TOKEN", "RULES_MSBUILD_PROJECT_CACHE_READ_ONLY"]:
            if key in ctx.configuration.default_shell_env:
                environment[key] = ctx.configuration.default_shell_env[key]
        cache_command = 'set -- "$@" --qualification-cache "$scratch/project-cache" --qualification-cache-url "${RULES_MSBUILD_PROJECT_CACHE_URL:?Set the qualification project-cache URL through --action_env}"'
    if seed_cache:
        cache_command += "\nseed_runner=" + quote(ctx.file.seed_runner.path) + '\nset -- "$@" --seed-build-cache "$base/$seed_runner"'
    command = """set -eu
base="$PWD"
dotnet="$base/$1"; runner="$base/$2/ProjectSync.dll"; stage="$base/$3"; output="$base/$4"
manifest="$base/$5"; version=$6; mappings=$7
shift 7
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
export DOTNET_ROOT="$(dirname "$dotnet")" DOTNET_CLI_HOME="$scratch/home"
export PATH="$DOTNET_ROOT:/usr/bin:/bin"
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_MULTILEVEL_LOOKUP=0
"$dotnet" "$runner" stage "$stage" "$scratch"
if [ -n "$mappings" ]; then set -- "$@" --mappings "$base/$mappings"; fi
%s
"$dotnet" "$runner" "$scratch/workspace" "$DOTNET_ROOT/sdk/$version" "$@" %s --inputs "$manifest" --runfiles "$scratch/runfiles"
mkdir -p "$output"
cp "$scratch/workspace/graph.generated.json" "$scratch/workspace/graph.generated.bzl" "$output/"
""" % (cache_command, " ".join([quote(flag) for flag in flags]))
    if ctx.attr.windows_isolation:
        command = """set -eu
export MSYS2_ARG_CONV_EXCL='*'
native() { cygpath -am "$1"; }
dotnet="$PWD/$1"
runner="$PWD/$2"
stage="$PWD/$3"
output="$PWD/$4"
manifest="$PWD/$5"
version="$6"
mappings="-"
if [ -n "$7" ]; then mappings="$(native "$PWD/$7")"; fi
shift 7
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
export DOTNET_ROOT="$(native "$(dirname "$dotnet")")" DOTNET_CLI_HOME="$(native "$scratch")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
"$dotnet" exec "$(native "$runner/ProjectSync.dll")" stage-copy "$(native "$stage")" "$(native "$scratch/staged")"
graph_runner=%s
"$dotnet" exec "$(native "$PWD/$graph_runner/GraphBuild.dll")" windows-sync "$DOTNET_ROOT" "$(native "$runner")" "$(native "$scratch/staged")" "$version" "$(native "$output")" "$(native "$manifest")" "$mappings" "$@" %s
""" % (quote(ctx.file.seed_runner.path), " ".join([quote(flag) for flag in flags]))
    ctx.actions.run_shell(
        arguments = [tc.dotnet.path, payload.path, stage.path, prepared.path, manifest.path, tc.sdk_version, ctx.file.mappings.path if ctx.file.mappings else ""] + ctx.attr.projects,
        command = command,
        env = environment,
        **action
    )
