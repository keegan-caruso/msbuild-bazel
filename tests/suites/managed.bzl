"""One focused Bazel test per xUnit class, sharing one locked assembly."""

load("@rules_shell//shell:sh_test.bzl", "sh_test")

_CASES = {
    "GraphPackagingOutputs": ["GraphBuild", "ProjectSync", "ArtifactTools"],
    "GraphQualify": ["GraphBuild"],
    "GraphDesignTime": ["GraphBuild"],
    "GraphPrivateAssets": ["GraphBuild"],
    "GraphCompilerReferences": ["GraphBuild", "ProjectSync"],
    "GraphConsumerReferences": ["GraphBuild", "ProjectSync"],
    "GraphInvalidation": ["GraphBuild", "ProjectSync"],
    "GraphReplay": ["GraphBuild"],
    "GraphSigning": ["GraphBuild", "ProjectSync"],
    "GraphSourceGroups": ["GraphBuild"],
    "GraphReviewedDependencies": ["GraphBuild", "ProjectSync"],
    "GraphEvaluationReuse": [],
    "GraphWeb": ["GraphBuild", "ProjectSync"],
    "GraphInitialTargets": ["GraphBuild"],
    "GraphResourceState": ["GraphBuild"],
    "GraphProfiling": ["GraphBuild"],
    "GraphReferenceRoles": ["GraphBuild", "ProjectSync"],
    "AppleContainer": [],
    "Bootstrap": [],
    "LauncherStaging": [],
    "ShellSetup": [],
    "Artifacts": ["ArtifactTools"],
    "GraphOutputs": ["ArtifactTools"],
    "NativePackages": ["ArtifactTools"],
    "RuntimeLayouts": ["ArtifactTools"],
    "PackageExtraction": ["ArtifactTools"],
    "SourceSdkArchiveTests": ["ArtifactTools"],
    "Coverage": ["ArtifactTools"],
    "CodeStyle": [],
    "NuGetUpdate": ["ProjectSync", "GraphBuild"],
    "PackageAcquisition": ["ProjectSync", "GraphBuild"],
    "CppCliRestore": ["ProjectSync", "GraphBuild"],
    "Observations": [],
    "Partitions": ["ProjectSync"],
    "SyncContracts": ["ProjectSync", "GraphBuild"],
    "RestoreContracts": ["ProjectSync", "GraphBuild"],
    "OutputContracts": ["ProjectSync", "GraphBuild"],
    "QualificationContracts": ["ProjectSync", "GraphBuild"],
    "CompileGlobs": ["ProjectSync", "GraphBuild"],
    "SyncInputs": ["ProjectSync", "GraphBuild"],
    "ProducerInputs": ["ProjectSync", "GraphBuild"],
    "PreparedInputs": ["ProjectSync", "GraphBuild"],
    "RestoreInputs": ["ProjectSync", "GraphBuild"],
    "LanguageInputs": ["ProjectSync", "GraphBuild"],
    "DesktopInputs": ["ProjectSync", "GraphBuild"],
    "ToolChecks": ["Tooling"],
}

_DATA = {
    "GraphEvaluationReuse": ["//tools/GraphBuild:sources"],
    "GraphReviewedDependencies": ["//:tests/graph_build/ShortDirectory.cs.txt", "//tools:ShortDirectory.cs"],
    "AppleContainer": ["//:.bazelversion", "//:containers/toolchain.Dockerfile", "//:scripts/run-apple-container.sh"],
    "Bootstrap": ["//:.bazelrc", "//:scripts/bazel.sh"],
    "LauncherStaging": ["//msbuild:graph-sandbox.sh", "//msbuild/private:defaults.bzl"],
    "ShellSetup": ["//:scripts/setup.sh"],
    "CodeStyle": ["//:.editorconfig", "//tools:Directory.Build.props"],
    "DesktopInputs": ["//tools:AnalyzerConfigs.cs", "//tools:DesktopGraphHost/Program.cs"],
    "ToolChecks": ["//:.bazelversion", "//:scripts/toolchains.json", "//:scripts/toolchain-pins.sh", "//:scripts/starlark-tools.json"],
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
            data = ["//:global.json", ":ManagedTests", "@test_dotnet//:dotnet", "@test_dotnet//:files"] + [":" + t for t in tools] + _DATA.get(case, []),
            size = "large",
        )
        tests.append(":" + target)
    native.test_suite(name = name, tests = tests)
