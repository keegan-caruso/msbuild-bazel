"""One focused Bazel test per xUnit class, sharing one locked assembly."""

load("@rules_python//python:defs.bzl", "py_binary")
load("@rules_shell//shell:sh_test.bzl", "sh_test")

_CASES = {
    "AppleContainer": [],
    "Bootstrap": [],
    "LauncherStaging": [],
    "CiDispatch": [],
    "ShellSetup": [],
    "Artifacts": ["ArtifactTools"],
    "SourceSdkArchiveTests": ["ArtifactTools"],
    "Coverage": ["ArtifactTools"],
    "CodeStyle": [],
    "NuGetUpdate": ["ProjectSync", "GraphBuild"],
    "Observations": [],
    "Partitions": ["ProjectSync"],
    "SyncContracts": ["ProjectSync", "GraphBuild"],
    "SyncInputs": ["ProjectSync", "GraphBuild"],
    "ToolChecks": ["Tooling"],
}

_DATA = {
    "AppleContainer": ["//:.bazelversion", "//:containers/toolchain.Dockerfile", "//:scripts/env.sh", "//:scripts/run-apple-container.sh"],
    "Bootstrap": ["//:.bazelrc", "//:scripts/env.sh", "//:scripts/bazel-launcher.sh", "//:scripts/bazel.sh"],
    "LauncherStaging": ["//msbuild:graph-sandbox.sh", "//msbuild/private:defaults.bzl"],
    "CiDispatch": ["//:scripts/ci-linux.sh", "//:scripts/env.sh", "//:scripts/validation.sh"],
    "ShellSetup": ["//:scripts/" + f for f in [
        "setup.sh",
        "env.sh",
        "tooling.sh",
        "dotnet.sh",
        "check.sh",
        "bazel-launcher.sh",
    ]],
    "CodeStyle": ["//:.editorconfig", "//:global.json", "//tools:Directory.Build.props"],
    "SyncInputs": ["//tools:AnalyzerConfigs.cs", "//tools:DesktopGraphHost/Program.cs"],
    "Partitions": [":partition_profile"],
    "ToolChecks": ["//:global.json", "//:.bazelversion", "//:scripts/toolchains.json", "//:scripts/toolchain-pins.sh", "//:scripts/starlark-tools.json"],
}

def managed_tests(name):
    """Register the managed test classes.

    Args:
        name: Label of the combined suite.
    """
    py_binary(
        name = "partition_profile",
        srcs = ["//:tests/graph_build/partition_profile.py"],
        main = "//:tests/graph_build/partition_profile.py",
        python_version = "3.14",
        testonly = True,
    )
    tests = []
    for case, tools in _CASES.items():
        target = "managed_" + case
        args = ["$(rootpath @test_dotnet//:dotnet)", "$(rootpath :ManagedTests)", case]
        for tool in tools:
            args.append("RULES_MSBUILD_%s=$(rootpath :%s)/%s.dll" % (tool.upper(), tool, tool))
        if case == "Partitions":
            args.append("RULES_MSBUILD_PARTITION_PROFILE=$(rootpath :partition_profile)")
        sh_test(
            name = target,
            srcs = ["run_managed.sh"],
            args = args,
            data = [":ManagedTests", "@test_dotnet//:dotnet", "@test_dotnet//:files"] + [":" + t for t in tools] + _DATA.get(case, []),
            size = "large",
        )
        tests.append(":" + target)
    native.test_suite(name = name, tests = tests)
