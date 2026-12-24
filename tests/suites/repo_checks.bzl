"""Bazel-owned .NET warning/format checks, Native AOT publishing, and release packaging."""

load("@rules_python//python:defs.bzl", "py_binary")
load("@rules_shell//shell:sh_test.bzl", "sh_test")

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

def _native_tools_bundle_impl(ctx):
    output = ctx.actions.declare_directory(ctx.label.name)
    packages = ctx.files.packages
    feed = packages[0].dirname if packages else ""
    ctx.actions.run_shell(
        inputs = depset(
            ctx.files.projects + ctx.files.srcs + packages,
            transitive = [ctx.attr.sdk[DefaultInfo].files],
        ),
        tools = [ctx.file.dotnet],
        outputs = [output],
        arguments = [ctx.file.dotnet.path, output.path, feed] + [p.path for p in ctx.files.projects],
        command = """set -euo pipefail
dotnet="$PWD/$1"
output="$PWD/$2"
feed="$3"
shift 3
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
export DOTNET_ROOT="$(dirname "$dotnet")"
export DOTNET_CLI_HOME="$scratch" HOME="$scratch" TMPDIR="$scratch"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0 MSBUILDDISABLENODEREUSE=1
export DOTNET_MULTILEVEL_LOOKUP=0 NUGET_PACKAGES="$scratch/packages"
mkdir -p "$output"
restore_args=()
if [[ -n "$feed" ]]; then
    printf '%s\\n' '<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>' > "$scratch/NuGet.Config"
    restore_args=(-p:RestoreSources="$PWD/$feed" -p:RestoreConfigFile="$scratch/NuGet.Config")
fi
rid="$("$dotnet" msbuild "$1" -nologo -getProperty:NETCoreSdkRuntimeIdentifier)"
rid="${rid%$'\\r'}"
case "$rid" in
    win-x64|win-arm64) suffix=.exe ;;
    *) suffix= ;;
esac
for project in "$@"; do
    tool="$(basename "$project" .csproj)"
    "$dotnet" publish "$PWD/$project" -c Release -r "$rid" \\
        --artifacts-path "$scratch/build" -o "$scratch/$tool" \\
        -p:PublishAot=true -p:DebugType=None -p:UseSharedCompilation=false \\
        -p:NuGetAudit=false ${restore_args[@]+"${restore_args[@]}"}
    cp "$scratch/$tool/$tool$suffix" "$output/"
done
printf '%s\\n' "$rid" > "$output/RID"
(
    cd "$output"
    if command -v sha256sum >/dev/null; then
        sha256sum Tooling"$suffix" ArtifactTools"$suffix" BuildLauncher"$suffix" > SHA256SUMS
    else
        shasum -a 256 Tooling"$suffix" ArtifactTools"$suffix" BuildLauncher"$suffix" > SHA256SUMS
    fi
)
""",
        execution_requirements = {"block-network": "1"} if packages else {"local": "1"},
        mnemonic = "MSBuildNativeToolsPublish",
    )
    return [DefaultInfo(files = depset([output]))]

native_tools_bundle = rule(
    implementation = _native_tools_bundle_impl,
    attrs = {
        "dotnet": attr.label(default = "@test_dotnet//:dotnet", allow_single_file = True, cfg = "exec"),
        "sdk": attr.label(default = "@test_dotnet//:files", cfg = "exec"),
        "packages": attr.label(allow_files = [".nupkg"]),
        "projects": attr.label_list(allow_files = [".csproj"], mandatory = True),
        "srcs": attr.label_list(allow_files = True, mandatory = True),
    },
)

def _release_bundle_impl(ctx):
    output = ctx.actions.declare_directory(ctx.label.name)
    args = ctx.actions.args()
    args.add(output.path)
    args.add(ctx.file.module_file.path)
    args.add(ctx.file.metadata.path)
    args.add(ctx.file.presubmit.path)
    args.add_all(ctx.files.srcs)
    args.set_param_file_format("multiline")
    args.use_param_file("@%s", use_always = True)
    ctx.actions.run(
        executable = ctx.executable._packager,
        arguments = [args],
        inputs = [ctx.file.module_file, ctx.file.metadata, ctx.file.presubmit] + ctx.files.srcs,
        outputs = [output],
        mnemonic = "MSBuildReleaseBundle",
    )
    return [DefaultInfo(files = depset([output]))]

_release_bundle = rule(
    implementation = _release_bundle_impl,
    attrs = {
        "module_file": attr.label(allow_single_file = True, mandatory = True),
        "metadata": attr.label(allow_single_file = True, mandatory = True),
        "presubmit": attr.label(allow_single_file = True, mandatory = True),
        "srcs": attr.label_list(allow_files = True, mandatory = True),
        "_packager": attr.label(default = ":package_release_tool", executable = True, cfg = "exec"),
    },
)

def release_bundle(name, **kwargs):
    """Declare a deterministic BCR source release archive bundle target."""
    py_binary(
        name = "package_release_tool",
        srcs = ["package_release.py"],
        main = "package_release.py",
        python_version = "3.14",
        tags = ["manual"],
    )
    _release_bundle(name = name, **kwargs)
