"""Check the actual Sync and NuGet declarations for each workspace entry format."""

load("@rules_testing//lib:unit_test.bzl", "unit_test")
load("//msbuild:defs.bzl", "msbuild_binary", "msbuild_explain", "msbuild_package_lock", "msbuild_test", "msbuild_workspace")
load(":helpers.bzl", "failure_test")

_ENTRIES = {"proj": "dirs.proj", "sln": "src/App.sln", "slnx": "App.slnx"}

def _fixture(ctx):
    ctx.file("BUILD.bazel", """
load("@rules_msbuild//tests/analysis:workspace_entries.bzl", "workspace_entry_test")
package(default_visibility = ["//visibility:public"])
workspace_entry_test(name = "test", entry = %s)
""" % repr(ctx.attr.entry))

    return ctx.repo_metadata(reproducible = True)

_workspace_fixture = repository_rule(implementation = _fixture, attrs = {"entry": attr.string(mandatory = True)})

def _repositories(ctx):
    for extension, entry in _ENTRIES.items():
        _workspace_fixture(name = "workspace_" + extension, entry = entry)
    return ctx.extension_metadata(reproducible = True)

workspace_entries = module_extension(implementation = _repositories)

def workspace_entry_test(name, entry):
    """Expand the workspace macro in an isolated root and inspect its declared entry.

    Args:
        name: Unit test name.
        entry: Expected sole root for Sync and NuGet.
    """
    msbuild_package_lock(name = "packages")
    msbuild_explain(name = "explain", target = "//:app", tags = ["manual"])
    msbuild_workspace(
        name = "workspace",
        entry = entry,
        apps = {"app": "App/App.csproj"},
        libraries = {"lib": "Library/Library.csproj"},
        tests = {"unit": "Tests/Tests.csproj"},
        package_lock = ":packages",
    )
    msbuild_binary(
        name = "gui",
        project = "App/App.csproj",
        framework = "net11.0",
        assembly_name = "Desktop",
        contract = ":scoped",
        output_path = "out/app",
        output_type = "WinExe",
    )
    msbuild_test(
        name = "suite",
        project = "Tests/Tests.csproj",
        framework = "net11.0",
        contract = ":scoped",
        test_protocol = "vstest",
        test_runner = {":microsoft.testplatform.cli__18.13.0": "contentFiles/any/net10.0/vstest.console.dll"},
        deps = [":gui"],
    )
    targets = native.existing_rules()

    def check(env):
        for target in ["sync", "update_packages"]:
            env.expect.that_collection(targets[target]["projects"]).contains_exactly([entry])
        env.expect.that_collection(targets["gui_group"]["winexe_projects"]).contains_exactly(["App/App.csproj"])
        env.expect.that_str(targets["gui_group"]["assembly_names"]["App/App.csproj"]).equals("Desktop")
        env.expect.that_str(targets["gui_group"]["output_paths"]["App/App.csproj"]).equals("out/app")
        env.expect.that_collection(targets["suite_group"]["executable_projects"]).has_size(0)
        env.expect.that_collection(targets["suite_group"]["deps"]).contains_exactly([":gui_group"])
        env.expect.that_collection(targets["suite_graph"]["external_projects"]).contains_exactly([":gui_graph"])
        env.expect.that_str(targets["suite_graph"]["contract"]).equals(":scoped")
        env.expect.that_str(targets["suite"]["test_protocol"]).equals("vstest")

    unit_test(name = name, impl = check)

def _invalid_entry(_ctx):
    # Exercise macro argument checks during analysis so expect_failure can
    # catch the diagnostic before any package declarations are attempted.
    msbuild_workspace(name = "workspace", entry = "App.csproj", apps = {"app": "App.csproj"})
    return []

_invalid = rule(implementation = _invalid_entry)

def workspace_entry_tests(name):
    _invalid(name = name + "_fixture", tags = ["manual"])
    failure_test(name + "_invalid", ":" + name + "_fixture", "msbuild_workspace entry must be a Traversal project (.proj) or solution (.sln or .slnx)")
    native.test_suite(
        name = name,
        tests = [":" + name + "_invalid"] + ["@workspace_" + ext + "//:test" for ext in _ENTRIES],
    )
