"""Exercise the production executable writer with a synthetic runtime and application."""

load("//msbuild/private:project_launch.bzl", "create_executable_launcher")
load("//msbuild/private:providers.bzl", "MSBuildRuntimeInfo")
load("//msbuild/private:shell_launcher.bzl", "LAUNCHER_MAKER_TOOLCHAIN", "SHELL_LAUNCHER_TOOLCHAINS", "SHELL_TOOLCHAIN", "shell_launcher_attrs", "write_shell_script")

visibility(["//tests/analysis", "//tests/integration"])

def _launchers(ctx):
    lookup = ctx.actions.declare_file("lookup")
    write_shell_script(ctx, lookup, 'resolve_runfile "$1"\nprintf "%s\\0%s\\0%s\\0" "$RULES_MSBUILD_RESOLVED_RUNFILE" "$RULES_MSBUILD_NATIVE_RUNFILE" "$runfiles_context"\n')
    scripts = [lookup]

    # The consumer supplies a private copy of these runfiles, including a fake
    # host that observes argument forwarding and cancellation.
    host = ctx.actions.declare_file("probe_host")
    app = ctx.actions.declare_file("probe_app")
    ctx.actions.write(host, "")
    ctx.actions.write(app, "")
    for mode in ["binary", "writable", "corerun", "conflict"]:
        name = "launch_" + mode
        runtime = MSBuildRuntimeInfo(
            directory = host,
            entry_point = "host",
            launch_mode = "corerun" if mode == "corerun" else "dotnet",
            environment = {"CUSTOM": "space ' $value"},
            files = depset([host]),
        )
        probe = struct(
            actions = ctx.actions,
            attr = struct(
                _launcher_windows_constraint = ctx.attr._launcher_windows_constraint,
                _shell_runfiles_dep = ctx.attr._shell_runfiles_dep,
                runtime_host = {MSBuildRuntimeInfo: runtime},
                env = {},
                test_settings = None,
                test_settings_output = "",
                expected_exit_code = 7 if mode == "writable" else 0,
                test_working_directory = "work" if mode == "writable" else "",
                test_output_dirs = ["results with space/nested"] if mode == "writable" else [],
            ),
            file = ctx.file,
            label = struct(name = name),
            runfiles = ctx.runfiles,
            target_platform_has_constraint = ctx.target_platform_has_constraint,
            toolchains = {Label("//msbuild:target_native_tools_type"): None, Label("//msbuild:native_tools_type"): None, SHELL_TOOLCHAIN: ctx.toolchains[SHELL_TOOLCHAIN], LAUNCHER_MAKER_TOOLCHAIN: ctx.toolchains[LAUNCHER_MAKER_TOOLCHAIN]},
            workspace_name = ctx.workspace_name,
        )
        data = [struct(file = ctx.file._project_launch_template, destination = "App.dll")] if mode == "conflict" else []
        providers = create_executable_launcher(probe, "App.dll", app, data, mode != "binary")

        # Keep both the script and its Windows wrapper from the production runfiles.
        files = providers[-1].default_runfiles.files.to_list()
        scripts.extend([f for f in files if f.basename in [name, name + ".exe"]])
    return [DefaultInfo(files = depset(scripts))]

launcher_fixtures = rule(
    implementation = _launchers,
    attrs = dict(shell_launcher_attrs(), _project_launch_template = attr.label(default = Label("//msbuild/private:project_launch.sh.tpl"), allow_single_file = True)),
    toolchains = SHELL_LAUNCHER_TOOLCHAINS,
)
