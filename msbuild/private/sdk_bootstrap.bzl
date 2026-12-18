"""SDK-only bootstrap actions; deliberately independent of MSBuild toolchains."""

load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "build_launcher")
load(":product.bzl", "product", "product_attrs")
load(":providers.bzl", "MSBuildRuntimeInfo")
load(":sdk_components.bzl", "sdk_components")

_RUNNER_FILES = [
    "ArtifactTools.dll",
    "ArtifactTools.deps.json",
    "ArtifactTools.runtimeconfig.json",
    "NuGet.Versioning.dll",
]

def bootstrap_project(ctx, dotnet, project, inputs, outputs, mnemonic, private_home = True, path_map = False, reuse_sdk_assemblies = False, packages = None, launcher = None):
    """Build a managed tool against a local restore source.

    Args:
        ctx: Calling rule context.
        dotnet: SDK executable.
        project: Tool project file.
        inputs: Project sources and SDK files.
        outputs: One tree artifact or individual files in the same directory.
        mnemonic: Bazel action mnemonic.
        private_home: Set HOME to the action's scratch directory.
        path_map: Preserve portable debug symbols with mapped source paths.
        launcher: Optional native BuildLauncher.
        packages: Optional declared directory of pinned packages for a locked test project.
        reuse_sdk_assemblies: Build a DLL-only adapter that resolves MSBuild from the SDK.
    """

    if launcher:
        ctx.actions.run(
            executable = launcher,
            inputs = inputs,
            tools = [dotnet],
            outputs = outputs,
            arguments = ["bootstrap", dotnet.path, project.path, outputs[0].path if outputs[0].is_directory else outputs[0].dirname, "1" if private_home else "0", "1" if path_map else "0", "1" if reuse_sdk_assemblies else "0", packages or "-"],
            mnemonic = mnemonic,
        )
        return

    # NuGet's first-run mutex needs a writable temp directory even with a private HOME.
    home = 'export HOME="$native_scratch" TMPDIR="$native_scratch"' if private_home else ""
    if path_map:
        setup = 'repository="$(native_path "$(dirname "$(dirname "$(dirname "$project")")")")"'
        properties = '-p:PathMap="$repository=/_/rules_msbuild%2C$native_scratch=/_/bootstrap"'
    else:
        setup = """export DOTNET_GENERATE_ASPNET_CERTIFICATE=false
export DOTNET_MULTILEVEL_LOOKUP=0 NUGET_PACKAGES="$native_scratch/packages"
cd "$scratch"
"""
        properties = "-p:DebugType=None"
    if packages:
        setup = 'feed="$(native_path "$PWD/$4")"\n' + setup
    if reuse_sdk_assemblies:
        properties += " -p:UseAppHost=false -p:RulesMSBuildCopyEngine=false"
    ctx.actions.run_shell(
        inputs = inputs,
        tools = [dotnet],
        env = {"rules_msbuild_platform": "windows" if dotnet.extension == "exe" else "posix"},
        outputs = outputs,
        arguments = [dotnet.path, project.path, outputs[0].path if outputs[0].is_directory else outputs[0].dirname] + ([packages] if packages else []),
        command = """set -eu
dotnet="$PWD/$1"
project="$PWD/$2"
output="$PWD/$3"
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
mkdir -p "$scratch/empty"
printf '%%s\\n' '<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>' > "$scratch/NuGet.Config"
native_path() {
    case "$rules_msbuild_platform" in
        windows) cygpath -am "$1" ;;
        *) printf '%%s\\n' "$1" ;;
    esac
}
case "$rules_msbuild_platform" in windows) export MSYS2_ARG_CONV_EXCL='*' ;; esac
native_scratch="$(native_path "$scratch")"
case "$rules_msbuild_platform" in
    windows)
        mkdir -p "$scratch/appdata" "$scratch/localappdata" "$scratch/programfiles"
        export USERPROFILE="$native_scratch" APPDATA="$native_scratch/appdata" LOCALAPPDATA="$native_scratch/localappdata"
        export PROGRAMFILES="$native_scratch/programfiles"
        export TEMP="$native_scratch" TMP="$native_scratch" SystemTemp="$native_scratch"
        export NUGET_PACKAGES="$native_scratch/packages"
        ;;
esac
export DOTNET_ROOT="$(native_path "$(dirname "$dotnet")")" DOTNET_CLI_HOME="$native_scratch"
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export DOTNET_CLI_USE_MSBUILD_SERVER=false MSBUILDUSESERVER=0
export DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false DOTNET_GENERATE_ASPNET_CERTIFICATE=false
export DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
%s
%s
"$dotnet" build "$(native_path "$project")" -c Release -o "$(native_path "$output")" --nologo \\
    -p:BaseIntermediateOutputPath="$native_scratch/obj/" -p:UseSharedCompilation=false \\
    -p:RestoreSources="%s" -p:RestoreConfigFile="$native_scratch/NuGet.Config" -p:NuGetAudit=false %s
""" % (home, setup, "$feed" if packages else "$native_scratch/empty", properties),
        mnemonic = mnemonic,
    )

def _runner(ctx):
    outputs = [ctx.actions.declare_file(ctx.label.name + "/" + name) for name in _RUNNER_FILES]
    sdk = sdk_components(ctx.executable.dotnet, ctx.files.sdk, ctx.attr.sdk_version)
    bootstrap_project(ctx, ctx.executable.dotnet, ctx.file.project, depset(ctx.files.sources, transitive = [sdk.managed]), outputs, "MSBuildRunnerBootstrap", launcher = build_launcher(ctx))
    return [DefaultInfo(files = depset(outputs)), OutputGroupInfo(runner = depset([outputs[0]]))]

sdk_runner = rule(
    implementation = _runner,
    toolchains = [NATIVE_TOOLS],
    attrs = {
        "dotnet": attr.label(executable = True, cfg = "exec", allow_single_file = True, mandatory = True),
        "sdk": attr.label(mandatory = True),
        "sdk_version": attr.string(default = "11.0.100"),
        "project": attr.label(allow_single_file = True, mandatory = True),
        "sources": attr.label(mandatory = True),
    },
)

def _runtime(ctx):
    for file in ctx.files.files:
        if not file.path.startswith(ctx.executable.dotnet.dirname + "/"):
            fail("SDK artifacts must be rooted beside dotnet: " + file.path)
    output = ctx.actions.declare_directory(ctx.label.name + ".runtime")
    args = ctx.actions.args()
    args.add(ctx.executable.dotnet.dirname)
    args.add(output.path)
    files = [file for file in ctx.files.files if not ctx.attr.runtime_only or file == ctx.executable.dotnet or file.path[len(ctx.executable.dotnet.dirname) + 1:].split("/")[0] in ["host", "shared"]]
    args.add_all(files)
    args.set_param_file_format("multiline")
    args.use_param_file("%s", use_always = True)
    launcher = build_launcher(ctx)
    if launcher:
        ctx.actions.run(executable = launcher, inputs = files, outputs = [output], arguments = ["runtime", args], mnemonic = "DotnetSdkRuntime")
    else:
        ctx.actions.run_shell(
            inputs = files,
            outputs = [output],
            arguments = [args],
            command = """set -eu
exec 3< "$1"
IFS= read -r root <&3
IFS= read -r output <&3
root="${root%$'\\r'}/"
output="${output%$'\\r'}"
mkdir -p "$output"
while IFS= read -r file <&3; do
    file="${file%$'\\r'}"
    relative="${file#"$root"}"
    test "$relative" != "$file"
    mkdir -p "$output/$(dirname "$relative")"
    cp -pL "$file" "$output/$relative"
done
""",
            mnemonic = "DotnetSdkRuntime",
        )
    identity = product(ctx, ctx.attr.version, ctx.attr.sdk_version)
    return [DefaultInfo(files = depset([output])), identity, MSBuildRuntimeInfo(
        product = identity,
        directory = output,
        entry_point = ctx.executable.dotnet.basename,
        launch_mode = "dotnet",
        runtime_identifier = ctx.attr.runtime_identifier,
        version = ctx.attr.version,
        # Consumers that can use the declared host in place need no runtime
        # tree action. Directory consumers still request the output above.
        runfiles_host = struct(dotnet = ctx.executable.dotnet, files = depset(files + [ctx.executable.dotnet])) if ctx.attr.runtime_only else None,
        environment = {},
        files = depset([output]),
    )]

sdk_runtime = rule(
    implementation = _runtime,
    toolchains = [NATIVE_TOOLS],
    attrs = product_attrs() | {
        "sdk_version": attr.string(),
        "dotnet": attr.label(allow_single_file = True, executable = True, cfg = "target", mandatory = True),
        "files": attr.label(mandatory = True),
        "runtime_only": attr.bool(default = False),
        "runtime_identifier": attr.string(mandatory = True),
        "version": attr.string(mandatory = True),
    },
)

def _runtime_toolchain(ctx):
    return [platform_common.ToolchainInfo(runtime = ctx.attr.runtime[MSBuildRuntimeInfo])]

sdk_runtime_toolchain = rule(
    implementation = _runtime_toolchain,
    attrs = {"runtime": attr.label(providers = [MSBuildRuntimeInfo], mandatory = True)},
)

# The registration constrains both platforms. Its runtime dependency follows
# the same transition as the compilation SDK, including the archive producer.
sdk_native_runtime_toolchain = rule(
    implementation = _runtime_toolchain,
    attrs = {"runtime": attr.label(providers = [MSBuildRuntimeInfo], cfg = "exec", mandatory = True)},
)
