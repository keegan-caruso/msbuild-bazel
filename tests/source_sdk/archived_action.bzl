"""Legacy archive-only qualification fixture for the Ubuntu rootfs recipes."""

load("//msbuild/source_sdk:source_action.bzl", "NativeDriverInfo", "native_driver")

def _archive(ctx):
    driver = ctx.attr.driver[NativeDriverInfo]
    host = driver.runtime.runfiles_host
    report = ctx.actions.declare_file(ctx.label.name + ".generated/result.tar")
    archive = ctx.actions.declare_file(ctx.label.name + ".generated/sdk.tar.gz")
    args = ctx.actions.args()
    args.add_all([driver.directory], format_each = "%s/Driver.dll", expand_directories = False)
    args.add_all([ctx.file.sandbox, ctx.file.native_tools, ctx.file.sources, "/source/build-native.sh", report, archive, "--bootstrap", ctx.file.bootstrap])
    if ctx.attr.system_bwrap:
        args.add("--system-bwrap")
    ctx.actions.run(
        executable = host.dotnet,
        arguments = [args],
        inputs = [ctx.file.sources, ctx.file.bootstrap],
        tools = depset([driver.directory, ctx.file.sandbox, ctx.file.native_tools], transitive = [host.files]),
        outputs = [archive, report],
        mnemonic = "SourceSdkBuild",
        execution_requirements = {"no-sandbox": "1", "no-remote-exec": "1", "block-network": "1"},
        env = {"LANG": "C.UTF-8"},
    )
    return [DefaultInfo(files = depset([archive])), OutputGroupInfo(evidence = depset([report]), driver = depset([driver.directory]))]

_archive_rule = rule(
    implementation = _archive,
    attrs = {
        "driver": attr.label(providers = [NativeDriverInfo], mandatory = True, cfg = "exec"),
        "system_bwrap": attr.bool(),
        "sandbox": attr.label(allow_single_file = True, mandatory = True, cfg = "exec"),
        "native_tools": attr.label(allow_single_file = True, mandatory = True, cfg = "exec"),
        "sources": attr.label(allow_single_file = True, mandatory = True),
        "bootstrap": attr.label(allow_single_file = True, mandatory = True),
    },
)

def source_sdk(name, driver_sdk, driver_project, driver_source, exec_compatible_with, **kwargs):
    """Reproduce the pre-Debian SDK archive for a prepared test workspace.

    Args:
        name: Archive target name.
        driver_sdk: Pinned controller SDK.
        driver_project: Driver project.
        driver_source: Driver source file.
        exec_compatible_with: Native Linux execution constraints.
        **kwargs: Archived inputs and bootstrap options.
    """
    native_driver(
        name = name + "_driver",
        driver_sdk = driver_sdk,
        driver_project = driver_project,
        driver_source = driver_source,
        exec_compatible_with = exec_compatible_with,
        tags = ["manual"],
        visibility = ["//visibility:private"],
    )
    _archive_rule(name = name, driver = ":" + name + "_driver", exec_compatible_with = exec_compatible_with, **kwargs)
