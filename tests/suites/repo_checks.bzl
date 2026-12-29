"""Bazel-owned .NET warning/format checks, and release packaging."""

load("@rules_shell//shell:sh_test.bzl", "sh_test")
load("//msbuild/testing:defs.bzl", "DOTNET_ISOLATED_ENV")

def dotnet_tool_check(name, project, srcs):
    """Run -warnaserror Release build and dotnet format check inside Bazel.

    Args:
        name: Test target name.
        project: Label of the .csproj file.
        srcs: Label of the project's declared source filegroup.
    """
    sh_test(
        name = name,
        size = "medium",
        srcs = ["check_dotnet_project.sh"],
        args = [
            "$(rootpath @test_dotnet//:dotnet)",
            "$(rootpath %s)" % project,
        ],
        data = [
            project,
            srcs,
            "@test_dotnet//:dotnet",
            "@test_dotnet//:files",
            "//:.editorconfig",
        ],
    )
