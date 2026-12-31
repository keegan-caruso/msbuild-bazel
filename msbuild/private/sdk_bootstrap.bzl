"""SDK-only bootstrap actions; deliberately independent of MSBuild toolchains."""

load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS_TYPE", "unified_native_tools", _NATIVE_TOOLS = "NATIVE_TOOLS", _build_launcher = "build_launcher")
load(":defaults.bzl", "DETERMINISTIC_BUILD_ENV", "DOTNET_ISOLATED_ENV", "shell_env_exports", "windows_dotnet_shell_prelude")
load(":product.bzl", "product", "product_attrs")
load(":providers.bzl", "MSBuildRuntimeInfo")
load(":sdk_components.bzl", "sdk_components_for_target")
load(":sdk_layout_files.bzl", "MSBuildSdkLayoutInfo", "sdk_prefix")

NATIVE_TOOLS = _NATIVE_TOOLS
build_launcher = _build_launcher

_RUNNER_FILES = [
    "ArtifactTools.dll",
    "ArtifactTools.deps.json",
    "ArtifactTools.runtimeconfig.json",
    "NuGet.Versioning.dll",
    "System.CommandLine.dll",
]

def bootstrap_project(ctx, dotnet, project, inputs, outputs, mnemonic, private_home = True, path_map = False, reuse_sdk_assemblies = False, packages = None, launcher = None, sdk_toolchain = None, sdk_files = depset()):
    """Build a managed tool against a local restore source.

    Args:
        ctx: Calling rule context.
        dotnet: SDK executable.
        project: Tool project file.
        inputs: Project sources and optional package feed.
        sdk_files: SDK execution closure.
        outputs: One tree artifact or individual files in the same directory.
        mnemonic: Bazel action mnemonic.
        private_home: Set HOME to the action's scratch directory.
        path_map: Preserve portable debug symbols with mapped source paths.
        launcher: Optional native BuildLauncher.
        sdk_toolchain: Toolchain supplying dotnet, or None for an explicit SDK attribute.
        packages: Optional declared directory of pinned packages for a locked test project.
        reuse_sdk_assemblies: Build a DLL-only adapter that resolves MSBuild from the SDK.
    """

    tools = depset([dotnet], transitive = [sdk_files])

    # The released launcher accepts the path-map switch but no extra MSBuild
    # arguments. MSBuild imports Deterministic from the action environment.
    env = dict(DETERMINISTIC_BUILD_ENV)
    if not outputs[0].is_directory:
        # sdk_runner declares individual files, without a PDB.
        env["DebugType"] = "None"
    if launcher:
        output = outputs[0].path if outputs[0].is_directory else outputs[0].dirname
        if unified_native_tools(ctx):
            request = ctx.actions.declare_file(ctx.label.name + "." + mnemonic + ".bootstrap.json")
            ctx.actions.write(request, json.encode({
                "dotnet": dotnet.path,
                "project": project.path,
                "output": output,
                "privateHome": private_home,
                "pathMap": path_map,
                "reuse": reuse_sdk_assemblies,
                "packages": packages,
            }))
            inputs = depset([request], transitive = [inputs])
            arguments = ["bootstrap", request.path]
        else:
            # Released v0.1.1 BuildLauncher protocol.
            arguments = ["bootstrap", dotnet.path, project.path, output, "1" if private_home else "0", "1" if path_map else "0", "1" if reuse_sdk_assemblies else "0", packages or "-"]
        ctx.actions.run(
            executable = launcher,
            toolchain = NATIVE_TOOLS_TYPE,
            inputs = inputs,
            tools = tools,
            execution_requirements = {"block-network": "1"},
            outputs = outputs,
            arguments = arguments,
            mnemonic = mnemonic,
            env = env,
        )
        return

    # NuGet's first-run mutex needs a writable temp directory even with a private HOME.
    home = 'export HOME="$native_scratch" TMPDIR="$native_scratch"' if private_home else ""
    if path_map:
        setup = 'repository="$(native_path "$(dirname "$(dirname "$(dirname "$project")")")")"'
        properties = '-p:PathMap="$native_scratch=/_/bootstrap%2C$repository=/_/rules_msbuild"'
    else:
        setup = """export DOTNET_MULTILEVEL_LOOKUP=0 NUGET_PACKAGES="$native_scratch/packages"
cd "$scratch"
"""
        properties = "-p:DebugType=None"
    if packages:
        setup = 'feed="$(native_path "$PWD/$4")"\n' + setup
    if reuse_sdk_assemblies:
        properties += " -p:UseAppHost=false -p:RulesMSBuildCopyEngine=false"
    ctx.actions.run_shell(
        toolchain = sdk_toolchain,
        inputs = inputs,
        tools = tools,
        execution_requirements = {"block-network": "1"},
        env = env | {"rules_msbuild_platform": "windows" if dotnet.extension == "exe" else "posix"},
        outputs = outputs,
        arguments = [dotnet.path, project.path, outputs[0].path if outputs[0].is_directory else outputs[0].dirname] + ([packages] if packages else []),
        command = """set -eu
dotnet="$PWD/$1"
project="$PWD/$2"
output="$PWD/$3"
scratch="$output/.bootstrap"
mkdir -p "$output"
mkdir "$scratch"
trap 'rm -rf "$scratch"' EXIT
mkdir -p "$scratch/empty"
printf '%%s\\n' '<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>' > "$scratch/NuGet.Config"
%s
export DOTNET_ROOT="$(native_path "$(dirname "$dotnet")")" DOTNET_CLI_HOME="$native_scratch"
%s
%s
%s
run_dotnet build "$(native_path "$project")" -c Release -o "$(native_path "$output")" --nologo \\
    -p:BaseIntermediateOutputPath="$native_scratch/obj/" -p:Deterministic=true -p:UseSharedCompilation=false \\
    -p:RestoreSources="%s" -p:RestoreConfigFile="$native_scratch/NuGet.Config" -p:NuGetAudit=false %s
""" % (windows_dotnet_shell_prelude(), shell_env_exports(DOTNET_ISOLATED_ENV), home, setup, "$feed" if packages else "$native_scratch/empty", properties),
        mnemonic = mnemonic,
    )

def _runner(ctx):
    outputs = [ctx.actions.declare_file(ctx.label.name + "/" + name) for name in _RUNNER_FILES]
    sdk = sdk_components_for_target(ctx.executable.dotnet, ctx.attr.sdk, ctx.attr.sdk_version)
    bootstrap_project(ctx, ctx.executable.dotnet, ctx.file.project, ctx.attr.sources[DefaultInfo].files, outputs, "MSBuildRunnerBootstrap", path_map = True, launcher = build_launcher(ctx), sdk_files = sdk.managed)
    return [DefaultInfo(files = depset(outputs)), OutputGroupInfo(runner = depset([outputs[0]]))]

sdk_runner = rule(
    implementation = _runner,
    toolchains = [NATIVE_TOOLS],
    attrs = {
        "dotnet": attr.label(executable = True, cfg = "exec", allow_single_file = True, mandatory = True),
        "sdk": attr.label(mandatory = True, cfg = "exec"),
        "sdk_version": attr.string(default = "11.0.101"),
        "project": attr.label(allow_single_file = True, mandatory = True),
        "sources": attr.label(mandatory = True),
    },
)

def _runtime(ctx):
    root = sdk_prefix(ctx.executable.dotnet)
    declared = ctx.attr.files[DefaultInfo].files
    layout = ctx.attr.files[MSBuildSdkLayoutInfo] if MSBuildSdkLayoutInfo in ctx.attr.files else None
    if layout != None and layout.dotnet == ctx.executable.dotnet and layout.host_runtime != None:
        files = layout.host_runtime if ctx.attr.runtime_only else declared
    else:
        selected = []

        # Validate every artifact, including files excluded by the runtime filter.
        # The unfiltered view can forward the original depset after validation.
        for file in declared.to_list():
            if not file.path.startswith(root):
                fail("SDK artifacts must be rooted beside dotnet: " + file.path)
            if ctx.attr.runtime_only and (file == ctx.executable.dotnet or file.path[len(root):].split("/")[0] in ["host", "shared"]):
                selected.append(file)
        files = depset(selected) if ctx.attr.runtime_only else declared
    output = ctx.actions.declare_directory(ctx.label.name + ".runtime")
    args = ctx.actions.args()

    # Use an explicit ./ prefix for root-package files, including for released native helpers.
    args.add(root.removesuffix("/") or ".")
    args.add(output.path)
    args.add_all(files, format_each = "%s" if root else "./%s")
    args.set_param_file_format("multiline")
    args.use_param_file("%s", use_always = True)
    launcher = build_launcher(ctx)
    if launcher:
        ctx.actions.run(executable = launcher, toolchain = NATIVE_TOOLS_TYPE, inputs = files, outputs = [output], arguments = ["runtime", args], mnemonic = "DotnetSdkRuntime")
    else:
        ctx.actions.run_shell(
            toolchain = None,
            inputs = files,
            outputs = [output],
            arguments = [args],
            command = """set -eu
exec 3< "$1"
IFS= read -r root <&3
IFS= read -r output <&3
cr="$(printf '\\r')"
root="${root%$cr}/"
output="${output%$cr}"
mkdir -p "$output"
while IFS= read -r file <&3; do
    file="${file%$cr}"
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
        runfiles_host = struct(dotnet = ctx.executable.dotnet, files = depset([ctx.executable.dotnet], transitive = [files])),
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
    sdk_host = getattr(ctx.attr, "sdk_host", None)
    return [platform_common.ToolchainInfo(
        runtime = ctx.attr.runtime[MSBuildRuntimeInfo],
        sdk_host = sdk_host[MSBuildRuntimeInfo] if sdk_host else None,
    )]

sdk_runtime_toolchain = rule(
    implementation = _runtime_toolchain,
    attrs = {
        "runtime": attr.label(providers = [MSBuildRuntimeInfo], mandatory = True),
        "sdk_host": attr.label(providers = [MSBuildRuntimeInfo]),
    },
)

# The registration constrains both platforms. Its runtime dependency follows
# the same transition as the compilation SDK, including the archive producer.
sdk_native_runtime_toolchain = rule(
    implementation = _runtime_toolchain,
    attrs = {"runtime": attr.label(providers = [MSBuildRuntimeInfo], cfg = "exec", mandatory = True)},
)
