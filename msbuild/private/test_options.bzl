"""Shared test protocol attributes and analysis checks."""

load(":paths.bzl", "safe_relative_path")
load(":providers.bzl", "MSBuildPackageInfo", "MSBuildRuntimeInfo")

visibility("private")

TEST_OPTIONS_ATTRS = {
    "adapter_host": attr.label(providers = [MSBuildRuntimeInfo], doc = "Explicit dotnet host for the managed test adapter. Required for corerun MTP."),
    "test_coverage_collector": attr.label_keyed_string_dict(providers = [MSBuildPackageInfo], doc = "Single locked package mapped to the VSTest coverage data-collector directory; searched in place without copying framework dependencies."),
    "test_coverage": attr.string(values = ["", "coverlet"], doc = "Coverage collector registered by the declared MTP extension or VSTest adapter; enabled only by bazel coverage."),
    "test_protocol": attr.string(default = "executable", values = ["executable", "mtp", "vstest"]),
    "expected_exit_code": attr.int(default = 0, doc = "Success status for executable tests (0 through 255)."),
    "test_settings": attr.label(allow_single_file = True),
    "test_settings_output": attr.string(),
    "test_filter_argument": attr.string(values = ["", "--filter", "--filter-query"]),
    "allow_empty_tests": attr.bool(),
    "env": attr.string_dict(),
    "test_diagnostics": attr.bool(),
    "test_output_dirs": attr.string_list(),
    "test_working_directory": attr.string(),
    "test_runner": attr.label_keyed_string_dict(providers = [MSBuildPackageInfo], doc = "Required for VSTest. Map one locked package to the console DLL path."),
    "test_adapters": attr.label_keyed_string_dict(providers = [MSBuildPackageInfo], doc = "Locked test adapter packages mapped to their adapter directory paths."),
}

def _validate_tool_paths(name, mapping, single = False):
    if single and len(mapping) > 1:
        fail(name + " accepts at most one package entry")
    for path in mapping.values():
        if not safe_relative_path(path):
            fail(name + " path must be a safe relative path: " + path)

def validate_test(ctx):
    """Reject unsupported or inconsistent test protocol declarations.

    Args:
        ctx: Test rule context.
    """
    _validate_tool_paths("test_runner", ctx.attr.test_runner, single = True)
    _validate_tool_paths("test_coverage_collector", ctx.attr.test_coverage_collector, single = True)
    _validate_tool_paths("test_adapters", ctx.attr.test_adapters)
    if ctx.attr.test_coverage_collector and not ctx.attr.test_coverage:
        fail("test_coverage_collector requires test_coverage = 'coverlet'")
    if ctx.attr.test_coverage_collector and ctx.attr.test_protocol != "vstest":
        fail("test_coverage_collector requires VSTest Coverlet coverage")
    if ctx.attr.test_protocol == "vstest" and ctx.attr.test_coverage == "coverlet" and not ctx.attr.test_coverage_collector:
        fail("VSTest Coverlet coverage requires test_coverage_collector")
    if ctx.attr.test_coverage and ctx.attr.test_protocol == "executable":
        fail("test_coverage requires the mtp or vstest test protocol")
    if ctx.attr.expected_exit_code < 0 or ctx.attr.expected_exit_code > 255:
        fail("expected_exit_code must be between 0 and 255")
    if ctx.attr.expected_exit_code != 0 and ctx.attr.test_protocol != "executable":
        fail("expected_exit_code requires the executable test protocol")
    if ctx.attr.test_settings and ctx.attr.test_settings_output:
        fail("Declare either test_settings or test_settings_output")
    for attribute in ["test_settings_output", "test_working_directory"]:
        path = getattr(ctx.attr, attribute)
        if path and (not safe_relative_path(path) or ":" in path):
            fail(attribute + " must be a safe relative path")
    directories = {path.lower(): True for path in ctx.attr.test_output_dirs}
    if len(directories) != len(ctx.attr.test_output_dirs):
        fail("test_output_dirs requires distinct directories")
    for path in directories:
        if not safe_relative_path(path) or ":" in path:
            fail("test_output_dirs requires safe relative paths: " + path)
        parts = path.split("/")
        if any(["/".join(parts[:i]) in directories for i in range(1, len(parts))]):
            fail("test_output_dirs cannot contain nested directories: " + path)
    if ctx.attr.test_protocol == "executable":
        if ctx.attr.adapter_host:
            fail("adapter_host requires the mtp or vstest test protocol")
        if ctx.attr.shard_count > 1:
            fail("Executable tests do not yet support sharding")
        if ctx.attr.test_filter_argument or ctx.attr.allow_empty_tests:
            fail("Executable tests do not support test_filter_argument or allow_empty_tests")
    if ctx.attr.test_diagnostics and ctx.attr.test_protocol != "vstest":
        fail("test_diagnostics currently requires VSTest")
    if ctx.attr.test_protocol == "vstest":
        if not ctx.attr.test_runner:
            fail("VSTest requires test_runner with one locked package mapped to the console DLL")
        if ctx.attr.test_filter_argument:
            fail("VSTest uses TestCaseFilter syntax; test_filter_argument is only for MTP")
    elif ctx.attr.test_runner or ctx.attr.test_adapters:
        fail("test_runner and test_adapters are only supported by VSTest")
