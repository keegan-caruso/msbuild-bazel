"""Create launchers for explicit executable and test projects."""

load(":coverage.bzl", "coverage_source_map")
load(":defaults.bzl", "shell_env_exports")
load(":graph_artifacts.bzl", "runtime_copy_candidate")
load(":native_tools.bzl", "artifact_action", "managed_launcher_env", "target_native_tools", "target_sdk", "windows_launcher", "windows_tools")
load(":paths.bzl", "safe_relative_path", _RUNTIME_TOOLCHAIN = "RUNTIME_TOOLCHAIN", _quote = "quote", _runfile = "runfile")
load(":providers.bzl", "MSBuildGraphInfo", "MSBuildPackageInfo", "MSBuildRuntimeInfo")
load(":shell_launcher.bzl", "bash_dotnet_host_prelude", "resolve_host_inputs", "runfiles_prelude", "shell_default_info", "write_shell_script")

def _runtime_entry(context, file, destination, index):
    entry = {"source": _runfile(context, file), "path": destination, "directory": file.is_directory}
    if index:
        entry["copies"] = _runfile(context, index)
    return entry

def _add_runtime_entries(content, context, rows, destinations):
    # Capture only a workspace name and the selected owner/prefix/index tuples,
    # not the rule context or the transitive graph's metadata dictionaries.
    def entries(row):
        owner, implementation, symbols = row
        return [
            "," + json.encode(_runtime_entry(context, file, prefix + file.basename, index))
            for own, prefix, index in destinations
            if runtime_copy_candidate(owner, own)
            for file in [implementation, symbols]
            if file
        ]

    content.add_all(rows, map_each = entries, expand_directories = False, allow_closure = True)

def project_layout(ctx, runtime, entry = None, launch = None):
    """Select a configured project from the build-time contract and export its runtime.

    Args:
        ctx: Graph consumer rule context.
        runtime: Declared directory for the selected layout.
        entry: Optional launcher request or entry filename output.
        launch: Optional native or managed launcher request template.
    """
    graph = ctx.attr.graph[MSBuildGraphInfo]
    request = ctx.actions.declare_file(ctx.label.name + ".selection.json")
    ctx.actions.write(request, json.encode({
        "contract": graph.contract.path,
        "workspace": graph.directory.path,
        "target": graph.target,
        "path": "",
        "output": runtime.path,
        "bazelInputs": True,
        "selection": {
            "project": ctx.attr.project,
            "framework": ctx.attr.framework,
            "entry": entry.path if entry else None,
            "launch": launch,
        },
    }))
    artifact_action(
        ctx,
        mode = "unified",
        arguments = ["graph-output", request.path],
        inputs = [graph.directory, graph.contract, request],
        outputs = [runtime, entry] if entry else [runtime],
        mnemonic = "MSBuildGraphRuntime" if entry else "MSBuildGraphLayout",
    )

def _write_launch_request(ctx, output, request, split_inputs, runtime):
    if request["assembly"] == None:
        project_layout(ctx, runtime, output, request)
        return
    if split_inputs == None:
        ctx.actions.write(output, json.encode(request))
        return

    # Every retained runtime has its extras tree and direct entry assembly.
    # Seed the JSON array with these entries, then append comma-prefixed rows.
    # Newlines between Args fragments are JSON whitespace, so the protocol is
    # unchanged and even an empty/inactive candidate closure stays valid.
    context = struct(workspace_name = ctx.workspace_name)
    direct = [json.encode(_runtime_entry(context, file, path, index)) for file, path, index in split_inputs.entries]
    if not direct:
        fail("Split runtime layout requires declared direct outputs")
    content = ctx.actions.args()
    content.set_param_file_format("multiline")
    content.add(json.encode(request)[:-1] + ',"runtimeLayout":[' + ",".join(direct))
    for rows, destinations in split_inputs.copies:
        _add_runtime_entries(content, context, rows, destinations)
    content.add("]}")
    ctx.actions.write(output, content)

def _runtime_files(runtime, split_inputs):
    return split_inputs.files if split_inputs != None else depset([runtime])

def _host_request(ctx, host, direct = None):
    request = {"directory": "" if direct else _runfile(ctx, host.directory), "entryPoint": host.entry_point, "launchMode": host.launch_mode, "runtimeIdentifier": host.runtime_identifier, "version": host.version, "environment": host.environment}
    if direct:
        request["entryFile"] = _runfile(ctx, direct.dotnet)
    return request

def _runtime_host(ctx):
    host = ctx.attr.runtime_host[MSBuildRuntimeInfo] if ctx.attr.runtime_host else None
    if host == None and ctx.toolchains[_RUNTIME_TOOLCHAIN] != None:
        host = ctx.toolchains[_RUNTIME_TOOLCHAIN].runtime
    if host == None:
        fail("No SDK runtime matches the target platform; declare a compatible SDK platform or runtime_host")
    return host

def _adapter_host(ctx, host):
    toolchain = ctx.toolchains[_RUNTIME_TOOLCHAIN]
    if toolchain != None and toolchain.runtime.launch_mode == "dotnet":
        return toolchain.runtime
    if host.launch_mode == "dotnet":
        return host
    fail("MTP/VSTest requires a target-compatible dotnet runtime toolchain or runtime_host to run the test adapter")

_WRITABLE_OPTIONS = ["test_settings", "test_settings_output", "test_filter_argument", "allow_empty_tests", "test_diagnostics", "test_output_dirs", "test_working_directory", "test_runner", "test_adapters"]

def supports_runfiles(ctx, test):
    """Check the selected host and executable test requirements.

    Args:
        ctx: Launcher rule context.
        test: Whether to check test settings.

    Returns:
        True when no writable or custom test layout is required.
    """
    if ctx.target_platform_has_constraint(ctx.attr._launcher_windows_constraint[platform_common.ConstraintValueInfo]):
        return False
    if test and (ctx.attr.test_protocol != "executable" or ctx.attr.expected_exit_code != 0 or
                 any([getattr(ctx.attr, name) for name in _WRITABLE_OPTIONS])):
        return False
    host = _runtime_host(ctx)
    return host.launch_mode == "dotnet" and not host.environment

def create_executable_launcher(ctx, assembly, runtime, runtime_data, test, app_files = None, split_inputs = None):
    """Run executable outputs using only their declared runtime host.

    Args:
        ctx: Project rule context.
        assembly: Entry assembly filename, or None for contract-time selection.
        runtime: Application output tree, or None when split_inputs or app_files is supplied.
        runtime_data: Direct runtime data file destinations.
        test: Whether to apply executable test options.
        app_files: Optional read-only runtime files keyed by app-relative path.
        split_inputs: Optional deferred runtime_manifest_inputs descriptor to bypass MSBuildGraphRuntime.

    Returns:
        Executable and optional test environment providers.
    """
    host = _runtime_host(ctx)
    if app_files and (host.launch_mode != "dotnet" or host.environment):
        fail("native_runfiles requires a dotnet host without custom environment")
    if app_files and test:
        if ctx.attr.expected_exit_code != 0:
            fail("native_runfiles requires expected_exit_code = 0")
        for attribute in _WRITABLE_OPTIONS:
            if getattr(ctx.attr, attribute):
                fail("native_runfiles does not support " + attribute)
    if test and (ctx.attr.test_settings or ctx.attr.test_settings_output):
        fail("Executable test filtering/settings is not supported")
    for path in [row.destination for row in runtime_data] + (ctx.attr.test_output_dirs if test else []):
        if not safe_relative_path(path):
            fail("Runtime destinations must be safe relative paths: " + path)
    win_tools = windows_tools(ctx)
    if win_tools:
        host_inputs = resolve_host_inputs(host, allow_direct = win_tools.unified)
        runtime_files = _runtime_files(runtime, split_inputs)
        request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
        request_data = {
            "runtimeHost": _host_request(ctx, host, direct = host_inputs.direct),
            "entry": "" if split_inputs != None else _runfile(ctx, runtime),
            "assembly": assembly.removesuffix(".dll") if assembly else None,
            "testOptions": {
                "protocol": "executable" if test else "application",
                "outputDirectories": ctx.attr.test_output_dirs if test else [],
                "workingDirectory": (ctx.attr.test_working_directory or None) if test else None,
                "expectedExitCode": ctx.attr.expected_exit_code if test else 0,
            },
            "data": [{"source": _runfile(ctx, row.file), "path": row.destination} for row in runtime_data],
        }
        _write_launch_request(ctx, request, request_data, split_inputs, runtime)
        return windows_launcher(ctx, win_tools, request, [host_inputs.input] + [row.file for row in runtime_data], depset(transitive = [host_inputs.files, runtime_files]), tool = "artifact_tools", outputs = runtime_files, environment = ctx.attr.env if test else {})
    if split_inputs != None:
        fail("Split executable inputs require a compatible Windows native launcher")
    launcher = ctx.actions.declare_file(ctx.label.name)
    outputs = ["output_directory " + _quote(path) for path in ctx.attr.test_output_dirs] if test else []
    collection = ["copy_output " + _quote(path) + " || copy_status=1" for path in ctx.attr.test_output_dirs] if test else []
    owned_environment = ["CORE_ROOT", "DOTNET_ROOT", "DOTNET_HOST_PATH", "DOTNET_MULTILEVEL_LOOKUP"] + ["DOTNET_ROOT_" + architecture for architecture in ["X64", "X86", "ARM", "ARM64"]]
    host_environment = " ".join([_quote(name + "=" + value) for name, value in host.environment.items() if name not in owned_environment])

    # Resolve the executable itself directly from the declared SDK when available
    # to avoid copying host/shared via DotnetSdkRuntime.
    host_inputs = resolve_host_inputs(host)
    aliases = {}
    if app_files:
        # Keep physical siblings for manifest-only launches and .NET's
        # canonical entry directory. Workspace symlinks use the same names.
        for row in runtime_data:
            link = app_files[row.destination]
            if not link.short_path.startswith("../"):
                aliases[link.short_path] = link
        files = [file for file in app_files.values() if file.short_path not in aliases]
        setup = ['cd -- "$runtime"']
        resolve = """resolve_runfile %s
input="${RULES_MSBUILD_RESOLVED_RUNFILE%%/*}" """ % _quote(_runfile(ctx, app_files[assembly]))
    else:
        files = [runtime] + [row.file for row in runtime_data]
        setup = ["resolve_runfile " + _quote(_runfile(ctx, row.file)) + "; copy_input \"$RULES_MSBUILD_RESOLVED_RUNFILE\" \"$temporary/\"" + _quote(row.destination) for row in runtime_data]
        resolve = """resolve_runfile %s
input="$RULES_MSBUILD_RESOLVED_RUNFILE" """ % _quote(_runfile(ctx, runtime))
    if assembly == None:
        entry = ctx.actions.declare_file(ctx.label.name + ".assembly")
        project_layout(ctx, runtime, entry)
        files.append(entry)
        resolve += """
resolve_runfile %s
assembly="$(<"$RULES_MSBUILD_RESOLVED_RUNFILE")" """ % _quote(_runfile(ctx, entry))
    ctx.actions.expand_template(
        template = ctx.file._project_launch_template,
        output = launcher,
        is_executable = True,
        substitutions = {
            "@@RUNFILES@@": runfiles_prelude(ctx),
            "@@HOST@@": bash_dotnet_host_prelude(
                ctx,
                host_inputs.input,
                host_inputs.direct,
                host.entry_point,
                exe_var = "host",
                native_exe_var = "native_host",
                on_missing = "|| fail 'declared runtime host is missing or not executable'",
                export_dotnet_root = False,
            ),
            "@@RESOLVE@@": resolve,
            "@@COLLECT@@": "\n".join(collection) or ":",
            "@@IS_TEST@@": "1" if test else "0",
            "@@READONLY@@": "1" if app_files else "0",
            "@@ASSEMBLY@@": _quote(assembly) if assembly else '"$assembly"',
            "@@WORKING_DIRECTORY@@": _quote(ctx.attr.test_working_directory if test else ""),
            "@@SETUP@@": "\n".join(setup),
            "@@CORE_ROOT@@": 'export CORE_ROOT="$native_host_root"' if host.launch_mode == "corerun" else "",
            "@@OUTPUTS@@": "\n".join(outputs),
            "@@HOST_ENV@@": host_environment,
            "@@EXPECTED@@": str(ctx.attr.expected_exit_code if test else 0),
        },
    )
    info = shell_default_info(
        ctx,
        launcher,
        files = [host_inputs.input] + files,
        transitive_files = host_inputs.files,
        symlinks = aliases,
        outputs = depset(app_files.values() if app_files else [runtime]),
    )
    return ([RunEnvironmentInfo(environment = ctx.attr.env)] if test else []) + [info]

def create_test_protocol_launcher(ctx, tc, name, runtime, runtime_data, coverage_sources = None, split_inputs = None):
    """Return the managed MTP/VSTest adapter and test environment.

    Args:
        ctx: Project rule context.
        tc: MSBuild toolchain.
        name: Assembly name, or None for contract-time selection.
        runtime: Compiled runtime output tree, or None when split_inputs is supplied.
        runtime_data: Direct runtime data file destinations.
        coverage_sources: Shared logical source path and File rows, highest priority first.
        split_inputs: Optional deferred runtime_manifest_inputs descriptor to bypass MSBuildGraphRuntime.

    Returns:
        The executable DefaultInfo and RunEnvironmentInfo providers.
    """
    if ctx.attr.test_protocol not in ["mtp", "vstest"]:
        fail("Managed test adapter requires the mtp or vstest protocol")
    coverage = ctx.attr.test_coverage if ctx.configuration.coverage_enabled else ""
    collector_item = ctx.attr.test_coverage_collector.items()[0] if coverage and ctx.attr.test_coverage_collector else None
    collector = (collector_item[0][MSBuildPackageInfo], collector_item[1]) if collector_item else None
    runner = None
    adapters = [(target[MSBuildPackageInfo], path) for target, path in ctx.attr.test_adapters.items()]
    runner_files = [package.files for package, _path in adapters]
    if collector:
        # Bazel 9.4 restricts coverage_support_files to private callers.
        # The adapter resolves this directory through the coverage test's runfiles.
        runner_files.append(collector[0].files)
    if ctx.attr.test_runner:
        def_target, def_path = ctx.attr.test_runner.items()[0]
        def_tool = def_target[MSBuildPackageInfo]
        runner_files.append(def_tool.files)
        runner = _runfile(ctx, def_tool.directory) + "/" + def_path
    elif ctx.attr.test_protocol == "vstest":
        sdk = target_sdk(ctx, tc, "VSTest SDK runner")
        runner = _runfile(ctx, sdk.dotnet).rsplit("/", 1)[0] + "/sdk/" + sdk.sdk_version + "/vstest.console.dll"
        runner_files.append(sdk.sdk)
    host = _runtime_host(ctx)
    use_windows_native = windows_tools(ctx)
    host_inputs = resolve_host_inputs(host, allow_direct = not use_windows_native or use_windows_native.unified)
    runtime_files = _runtime_files(runtime, split_inputs)
    launch_request = ctx.actions.declare_file(ctx.label.name + ".launch.json")
    request_data = {
        "runtimeHost": _host_request(ctx, host, direct = host_inputs.direct),
        "entry": "" if split_inputs != None else _runfile(ctx, runtime),
        "assembly": name,
        "testOptions": {
            "protocol": ctx.attr.test_protocol,
            "coverage": coverage,
            "coverageSources": coverage_source_map(coverage_sources) if coverage else {},
            "coverageCollector": _runfile(ctx, collector[0].directory) + "/" + collector[1] if collector else None,
            "settings": _runfile(ctx, ctx.file.test_settings) if ctx.file.test_settings else None,
            "settingsOutput": ctx.attr.test_settings_output or None,
            "filterArgument": ctx.attr.test_filter_argument,
            "allowEmpty": ctx.attr.allow_empty_tests,
            "diagnostics": ctx.attr.test_diagnostics,
            "outputDirectories": ctx.attr.test_output_dirs,
            "workingDirectory": ctx.attr.test_working_directory or None,
            "runner": runner,
            "adapters": [_runfile(ctx, package.directory) + "/" + path for package, path in adapters],
        },
        "data": [{"source": _runfile(ctx, row.file), "path": row.destination} for row in runtime_data],
    }
    _write_launch_request(ctx, launch_request, request_data, split_inputs, runtime)
    data_files = [row.file for row in runtime_data] + ([ctx.file.test_settings] if ctx.file.test_settings else [])
    if use_windows_native:
        files = [host_inputs.input] + data_files
        transitive = depset(transitive = [host_inputs.files, runtime_files] + runner_files)
        return windows_launcher(ctx, use_windows_native, launch_request, files, transitive, tool = "artifact_tools", outputs = runtime_files, environment = ctx.attr.env)
    native_tools = target_native_tools(ctx)
    if native_tools and native_tools.unified:
        launcher = ctx.actions.declare_file(ctx.label.name)
        script = """#!/usr/bin/env bash
set -euo pipefail
export RULES_MSBUILD_RUNFILES="$runfiles_context"
resolve_runfile %s
artifact_tools="$RULES_MSBUILD_RESOLVED_RUNFILE"
resolve_runfile %s
request="$RULES_MSBUILD_NATIVE_RUNFILE"
exec "$artifact_tools" test-protocol "$request" "$@"
""" % (
            _quote(_runfile(ctx, native_tools.artifact_tools)),
            _quote(_runfile(ctx, launch_request)),
        )
        write_shell_script(ctx, launcher, script)
        info = shell_default_info(
            ctx,
            launcher,
            outputs = runtime_files,
            files = [native_tools.artifact_tools, launch_request, host_inputs.input] + data_files,
            transitive_files = depset(transitive = [host_inputs.files, runtime_files] + runner_files),
        )
        return [RunEnvironmentInfo(environment = ctx.attr.env), info]
    target_sdk(ctx, tc, "Managed MTP/VSTest adapter")
    launcher_env = managed_launcher_env(ctx, tc)
    adapter_host = _adapter_host(ctx, host)
    adapter_inputs = resolve_host_inputs(adapter_host)
    launcher = ctx.actions.declare_file(ctx.label.name)
    script = """#!/usr/bin/env bash
set -euo pipefail
export RULES_MSBUILD_RUNFILES="$runfiles_context"
%s
resolve_runfile %s
runner="$RULES_MSBUILD_NATIVE_RUNFILE"
resolve_runfile %s
request="$RULES_MSBUILD_NATIVE_RUNFILE"
%s
exec "$dotnet" "$runner" test-protocol "$request" "$@"
""" % (
        bash_dotnet_host_prelude(
            ctx,
            adapter_inputs.input,
            adapter_inputs.direct,
            adapter_host.entry_point,
            root_var = "adapter_root",
            native_root_var = "adapter_native_root",
            exe_var = "dotnet",
        ),
        _quote(_runfile(ctx, tc.runner)),
        _quote(_runfile(ctx, launch_request)),
        shell_env_exports(launcher_env) if launcher_env else "",
    )
    write_shell_script(ctx, launcher, script)
    host_list = [host_inputs.input] + ([adapter_inputs.input] if adapter_inputs.input != host_inputs.input else [])
    info = shell_default_info(
        ctx,
        launcher,
        outputs = runtime_files,
        files = [tc.runner, launch_request] + host_list + data_files,
        transitive_files = depset(transitive = [host_inputs.files, adapter_inputs.files, tc.runner_support, runtime_files] + runner_files),
    )
    return [RunEnvironmentInfo(environment = ctx.attr.env), info]
