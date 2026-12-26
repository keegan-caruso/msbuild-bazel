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
            ctx.files.projects + ctx.files.srcs + ctx.files.license_files + packages,
            transitive = [ctx.attr.sdk[DefaultInfo].files],
        ),
        tools = [ctx.file.dotnet],
        outputs = [output],
        arguments = [
            ctx.file.dotnet.path,
            output.path,
            feed,
            str(len(ctx.files.license_files)),
        ] + [f.path for f in ctx.files.license_files] + [p.path for p in ctx.files.projects],
        command = """set -euo pipefail
dotnet="$PWD/$1"
output="$PWD/$2"
feed="$3"
license_count="$4"
shift 4
licenses=()
for ((i = 0; i < license_count; ++i)); do
    licenses+=("$PWD/$1")
    shift
done
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
export DOTNET_ROOT="$(dirname "$dotnet")"
export DOTNET_CLI_HOME="$scratch" HOME="$scratch" TMPDIR="$scratch"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0 MSBUILDDISABLENODEREUSE=1
export DOTNET_MULTILEVEL_LOOKUP=0 NUGET_PACKAGES="$scratch/packages"
mkdir -p "$output/bin" "$output/licenses" "$scratch/work"
cp -RL tools "$scratch/work/"
chmod -R u+w "$scratch/work"
restore_args=()
if [[ -n "$feed" ]]; then
    printf '%s\\n' '<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>' > "$scratch/NuGet.Config"
    restore_args=(-p:RestoreSources="$PWD/$feed" -p:RestoreConfigFile="$scratch/NuGet.Config")
fi
rid="$("$dotnet" msbuild "$scratch/work/$1" -nologo -getProperty:NETCoreSdkRuntimeIdentifier)"
rid="${rid%$'\\r'}"
version="$("$dotnet" msbuild "$scratch/work/$1" -nologo -getProperty:BundledNETCoreAppPackageVersion)"
version="${version%$'\\r'}"
case "$rid" in
    win-x64|win-arm64) suffix=.exe ;;
    *) suffix= ;;
esac
sha256_file() {
    if command -v sha256sum >/dev/null; then
        sha256sum "$@"
    else
        shasum -a 256 "$@"
    fi
}
published=()
for project in "$@"; do
    tool="$(basename "$project" .csproj)"
    "$dotnet" publish "$scratch/work/$project" -c Release -r "$rid" \\
        --artifacts-path "$scratch/build" -o "$scratch/$tool" \\
        -p:PublishAot=true -p:DebugType=None -p:UseSharedCompilation=false \\
        -p:NuGetAudit=false ${restore_args[@]+"${restore_args[@]}"}
    cp "$scratch/$tool/$tool$suffix" "$output/bin/"
    published+=("$tool$suffix")
done
printf '%s\\n' "$rid" > "$output/RID"
(
    cd "$output/bin"
    sha256_file "${published[@]}" > SHA256SUMS
)
for license in "${licenses[@]}"; do
    cp "$license" "$output/licenses/"
done
cp "$DOTNET_ROOT/LICENSE.txt" "$output/licenses/dotnet.txt"
cp "$DOTNET_ROOT/ThirdPartyNotices.txt" "$output/licenses/dotnet-notices.txt"
pack="$NUGET_PACKAGES/microsoft.netcore.app.runtime.nativeaot.$rid/$version"
cp "$pack/LICENSE.TXT" "$output/licenses/runtime.txt"
cp "$pack/THIRD-PARTY-NOTICES.TXT" "$output/licenses/runtime-notices.txt"
archive="rules-msbuild-tools-$rid.tar.gz"
COPYFILE_DISABLE=1 tar -czf "$output/$archive" -C "$output" RID licenses -C "$output/bin" \\
    "${published[@]}" SHA256SUMS
(
    cd "$output"
    sha256_file "$archive" > "$archive.sha256"
)
""",
        execution_requirements = {"block-network": "1"} if packages else {"local": "1"},
        mnemonic = "MSBuildNativeToolsPublish",
        use_default_shell_env = True,
    )
    return [DefaultInfo(files = depset([output]))]

native_tools_bundle = rule(
    implementation = _native_tools_bundle_impl,
    attrs = {
        "dotnet": attr.label(default = "@test_dotnet//:dotnet", allow_single_file = True, cfg = "exec"),
        "license_files": attr.label_list(allow_files = True, mandatory = True),
        "packages": attr.label(allow_files = [".nupkg"]),
        "projects": attr.label_list(allow_files = [".csproj"], mandatory = True),
        "sdk": attr.label(default = "@test_dotnet//:files", cfg = "exec"),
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
