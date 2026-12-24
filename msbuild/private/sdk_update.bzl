"""Executable SDK maintenance target, requiring neither an SDK nor shell rules on POSIX."""

load(":shell_launcher.bzl", "SHELL_TOOLCHAIN", "shell_launcher", "shell_launcher_attrs")

def _update(ctx):
    script = ctx.actions.declare_file(ctx.label.name + ".launcher.sh")
    ctx.actions.expand_template(
        template = ctx.file.script,
        output = script,
        substitutions = {},
        is_executable = True,
    )
    executable = shell_launcher(ctx, script)
    return [DefaultInfo(executable = executable, runfiles = ctx.runfiles(files = [script]))]

sdk_update = rule(
    implementation = _update,
    executable = True,
    toolchains = [config_common.toolchain_type(SHELL_TOOLCHAIN, mandatory = False)],
    attrs = {"script": attr.label(allow_single_file = True, mandatory = True)} | shell_launcher_attrs(),
)
