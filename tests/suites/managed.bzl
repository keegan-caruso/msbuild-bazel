"""One focused Bazel test per xUnit class, sharing one locked assembly."""

load("@rules_shell//shell:sh_test.bzl", "sh_test")

_CASES = {
    "Bootstrap": [],
    "LauncherStaging": [],
    "CiDispatch": [],
    "ShellSetup": [],
    "Artifacts": ["ArtifactTools"],
    "Coverage": ["ArtifactTools"],
    "CodeStyle": [],
    "NuGetUpdate": ["ProjectSync", "GraphBuild"],
    "Observations": [],
    "Partitions": ["ProjectSync"],
    "SyncContracts": ["ProjectSync", "GraphBuild"],
    "SyncInputs": ["ProjectSync", "GraphBuild"],
}

_DATA = {
    "Bootstrap": ["//:.bazelrc", "//:scripts/env.sh", "//:scripts/bazel-launcher.sh", "//:scripts/bazel.sh"],
    "LauncherStaging": ["//msbuild/private:defaults.bzl"],
    "CiDispatch": ["//:scripts/ci-linux.sh", "//:scripts/env.sh", "//:scripts/validation.sh"],
    "ShellSetup": ["//:scripts/" + f for f in [
        "setup.sh",
        "env.sh",
        "dotnet.sh",
        "check.sh",
        "bazel-launcher.sh",
    ]],
    "CodeStyle": ["//:.editorconfig", "//:global.json", "//tools:Directory.Build.props"],
    "SyncInputs": ["//tools:AnalyzerConfigs.cs", "//tools:DesktopGraphHost/Program.cs"],
}

def managed_tests(name):
    """Register the managed test classes.

    Args:
        name: Label of the combined suite.
    """
    tests = []
    for case, tools in _CASES.items():
        target = "managed_" + case
        args = ["$(rootpath @test_dotnet//:dotnet)", "$(rootpath :ManagedTests)", case]
        for tool in tools:
            args.append("RULES_MSBUILD_%s=$(rootpath :%s)/%s.dll" % (tool.upper(), tool, tool))
        sh_test(
            name = target,
            srcs = ["run_managed.sh"],
            args = args,
            data = [":ManagedTests", "@test_dotnet//:dotnet", "@test_dotnet//:files"] + [":" + t for t in tools] + _DATA.get(case, []),
            size = "large",
        )
        tests.append(":" + target)
    native.test_suite(name = name, tests = tests)
