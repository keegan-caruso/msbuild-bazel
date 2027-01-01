"""Bootstrap tools directly with their SDK and stage runtimes using execution tools."""

load("//msbuild/private:artifact_tools.bzl", "ARTIFACT_TOOLCHAINS", "artifact_action")
load(":defaults.bzl", "DETERMINISTIC_BUILD_ENV", "DOTNET_ISOLATED_ENV")
load(":graph_artifacts.bzl", "compose_layout", "layout_args")
load(":paths.bzl", "TOOLCHAIN")
load(":product.bzl", "product", "product_attrs")
load(":providers.bzl", "MSBuildRuntimeInfo")
load(":sdk_components.bzl", "sdk_components_for_target")
load(":sdk_layout_files.bzl", "MSBuildSdkLayoutInfo", "sdk_prefix")

_RUNNER_PAYLOAD = [
    "ArtifactTools.dll",
    "ArtifactTools.deps.json",
    "ArtifactTools.runtimeconfig.json",
]
_RUNNER_REFERENCES = [
    "Microsoft.NET.HostModel.dll",
    "NuGet.Versioning.dll",
    "System.CommandLine.dll",
]
_SOURCE_FILES = [
    "SourceTools.dll",
    "SourceTools.deps.json",
    "SourceTools.runtimeconfig.json",
    "System.CommandLine.dll",
]

def bootstrap_project(ctx, dotnet, project, inputs, outputs, mnemonic, sdk_version, private_home = True, path_map = False, reuse_sdk_assemblies = False, packages = None, sdk_files = depset()):
    """Build a managed tool against a local restore source.

    Args:
        ctx: Calling rule context.
        dotnet: SDK executable.
        project: Tool project file.
        inputs: Project sources and optional package feed.
        sdk_files: SDK execution closure.
        sdk_version: Exact directory containing MSBuild.dll under sdk/.
        outputs: One tree artifact or individual files in the same directory.
        mnemonic: Bazel action mnemonic.
        private_home: Set HOME to the action's scratch directory.
        path_map: Preserve portable debug symbols with mapped source paths.
        packages: Optional declared directory of pinned packages for a locked test project.
        reuse_sdk_assemblies: Build a DLL-only adapter that resolves MSBuild from the SDK.
    """

    tools = depset([dotnet], transitive = [sdk_files])

    env = dict(DETERMINISTIC_BUILD_ENV)
    if not outputs[0].is_directory:
        # sdk_runner declares individual files, without a PDB.
        env["DebugType"] = "None"

    # The SDK builds its own tools. Pass paths as properties, keeping
    # the project independent of the host shell and the execroot location.
    wrapper = ctx.actions.declare_file(ctx.label.name + "." + mnemonic + ".proj")
    ctx.actions.write(wrapper, _BOOTSTRAP_PROJECT)
    output = outputs[0].path if outputs[0].is_directory else outputs[0].dirname
    scratch = output + "/.bootstrap"
    env.update(DOTNET_ISOLATED_ENV)
    env.update({"DOTNET_CLI_HOME": scratch, "DOTNET_MULTILEVEL_LOOKUP": "0"})
    if private_home:
        env["HOME"] = scratch
    if dotnet.extension != "exe":
        # MSBuild runs Restore from the project directory. .NET 10 needs an
        # existing writable directory for the NuGet migration mutex there.
        depth = len(project.dirname.split("/")) if project.dirname else 0
        env["XDG_RUNTIME_DIR"] = "../" * depth + scratch
    if dotnet.extension == "exe":
        env.update({
            "USERPROFILE": scratch,
            "APPDATA": scratch + "/appdata",
            "LOCALAPPDATA": scratch + "/localappdata",
            "PROGRAMFILES": scratch + "/programfiles",
            "PROGRAMFILES(X86)": scratch + "/programfiles-x86",
        })
    arguments = [
        # Run MSBuild without CLI first-use setup (including NuGet migrations).
        "exec",
        sdk_prefix(dotnet) + "sdk/" + sdk_version + "/MSBuild.dll",
        wrapper.path,
        "-nologo",
        "-verbosity:minimal",
        "-p:InputProject=" + project.path,
        "-p:Destination=" + output,
        "-p:Deterministic=true",
        "-p:UseSharedCompilation=false",
    ]
    if path_map:
        arguments.append("-p:MapSources=true")
    else:
        arguments.append("-p:DebugType=None")
    if packages:
        arguments.append("-p:LocalFeed=" + packages)
    if reuse_sdk_assemblies:
        arguments.extend(["-p:UseAppHost=false", "-p:RulesMSBuildCopyEngine=false"])
    wrapper_inputs = [wrapper]
    if packages and dotnet.extension == "exe":
        # Windows locks task assemblies in the restored package tree until
        # MSBuild exits. Let a child run the same build before removing it.
        response = ctx.actions.declare_file(wrapper.basename + ".rsp", sibling = wrapper)
        ctx.actions.write(response, "\n".join(['"%s"' % arg for arg in arguments[2:]]))
        wrapper_inputs.append(response)
        arguments.append("-t:BuildInChild;Cleanup")
    ctx.actions.run(
        executable = dotnet,
        inputs = depset(wrapper_inputs, transitive = [inputs]),
        tools = tools,
        toolchain = None,
        execution_requirements = {"block-network": "1"},
        env = env,
        outputs = outputs,
        arguments = arguments,
        mnemonic = mnemonic,
    )

_BOOTSTRAP_PROJECT = """<Project DefaultTargets="Bootstrap;Cleanup">
  <PropertyGroup>
    <ProjectPath>$(MSBuildStartupDirectory)/$(InputProject)</ProjectPath>
    <PublishDir>$(MSBuildStartupDirectory)/$(Destination)</PublishDir>
    <Scratch>$(PublishDir)/.bootstrap</Scratch>
    <Feed>$(Scratch)/empty</Feed>
    <Feed Condition="'$(LocalFeed)' != ''">$(MSBuildStartupDirectory)/$(LocalFeed)</Feed>
    <Config>$(Scratch)/NuGet.Config</Config>
    <BuildProperties>CscEnvironment=DOTNET_ROOT=$(MSBuildBinPath)/../..;Configuration=Release;OutputPath=$(PublishDir)/;AppendTargetFrameworkToOutputPath=false;BaseIntermediateOutputPath=$(Scratch)/obj/;RestoreSources=$(Feed);RestoreConfigFile=$(Config);RestorePackagesPath=$(Scratch)/packages;NuGetAudit=false</BuildProperties>
    <Repository>$([System.IO.Path]::GetFullPath('$(ProjectPath)/../../..'))</Repository>
    <BuildProperties Condition="'$(MapSources)' == 'true'">$(BuildProperties);PathMap=$(Scratch)=/_/bootstrap%2C$(Repository)=/_/rules_msbuild</BuildProperties>
  </PropertyGroup>
  <Target Name="Bootstrap">
    <MakeDir Directories="$(Scratch)/empty" />
    <WriteLinesToFile File="$(Config)" Overwrite="true" Lines="&lt;configuration&gt;&lt;packageSources&gt;&lt;clear/&gt;&lt;/packageSources&gt;&lt;fallbackPackageFolders&gt;&lt;clear/&gt;&lt;/fallbackPackageFolders&gt;&lt;/configuration&gt;" />
    <MSBuild Projects="$(ProjectPath)" Targets="Restore" Properties="$(BuildProperties)" />
    <MSBuild Projects="$(ProjectPath)" Targets="Build" Properties="$(BuildProperties);Restore=false" />
  </Target>
  <Target Name="BuildInChild">
    <Exec WorkingDirectory="$(MSBuildStartupDirectory)"
          Command="&quot;$(MSBuildBinPath)/../../dotnet.exe&quot; exec &quot;$(MSBuildBinPath)/MSBuild.dll&quot; @&quot;$(MSBuildProjectFullPath).rsp&quot; -t:Bootstrap" />
  </Target>
  <Target Name="Cleanup">
    <RemoveDir Directories="$(Scratch)" />
  </Target>
</Project>
"""

def _runner(ctx):
    files = _SOURCE_FILES if ctx.attr.source_tools else _RUNNER_PAYLOAD + _RUNNER_REFERENCES
    mnemonic = "MSBuildSourceToolsBootstrap" if ctx.attr.source_tools else "MSBuildRunnerBootstrap"
    outputs = [ctx.actions.declare_file(ctx.label.name + "/" + name) for name in files]
    sdk = sdk_components_for_target(ctx.executable.dotnet, ctx.attr.sdk, ctx.attr.sdk_version)
    bootstrap_project(ctx, ctx.executable.dotnet, ctx.file.project, ctx.attr.sources[DefaultInfo].files, outputs, mnemonic, sdk_version = ctx.attr.sdk_version, path_map = True, sdk_files = sdk.managed)
    return [DefaultInfo(files = depset(outputs)), OutputGroupInfo(runner = depset([outputs[0]]))]

sdk_runner = rule(
    implementation = _runner,
    attrs = {
        "dotnet": attr.label(executable = True, cfg = "exec", allow_single_file = True, mandatory = True),
        "sdk": attr.label(mandatory = True, cfg = "exec"),
        "sdk_version": attr.string(mandatory = True),
        "source_tools": attr.bool(),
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

    # Use an explicit ./ prefix for root-package files.
    args.add(root.removesuffix("/") or ".")
    args.add(output.path)
    args.add_all(files, format_each = "%s" if root else "./%s")
    args.set_param_file_format("multiline")
    args.use_param_file("%s", use_always = True)

    # The target SDK can belong to a different OS. Only run execution tools.
    artifact_action(
        ctx,
        inputs = [],
        transitive = [files],
        outputs = [output],
        arguments = ["runtime", args],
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
    toolchains = ARTIFACT_TOOLCHAINS,
    attrs = product_attrs() | {
        "sdk_version": attr.string(),
        "dotnet": attr.label(allow_single_file = True, executable = True, cfg = "target", mandatory = True),
        "files": attr.label(mandatory = True),
        "runtime_only": attr.bool(default = False),
        "runtime_identifier": attr.string(mandatory = True),
        "version": attr.string(mandatory = True),
    },
)

def windows_launcher_runtime(ctx, host):
    """Prepare the PE runtime from a full target SDK when the template is available.

    Args:
        ctx: Toolchain or launcher rule context.
        host: Target SDK runtime provider.

    Returns:
        Template and launcher directory, or None when the SDK cannot host the PE.
    """

    # The PE must start before managed code can read a runfiles manifest.
    # Share one physical runtime and helper per target SDK across all launchers.
    tc = ctx.toolchains[TOOLCHAIN]
    if not getattr(host, "runfiles_host", None) or tc.sdk_version != host.product.sdk_version:
        return None
    root = sdk_prefix(host.runfiles_host.dotnet)
    rid = host.runtime_identifier
    template = "packs/Microsoft.NETCore.App.Host.%s/%s/runtimes/%s/native/apphost.exe" % (rid, host.version, rid)
    sdk = "sdk/" + tc.sdk_version + "/"
    references = {sdk + name: name for name in _RUNNER_REFERENCES}
    runtime = ("host/fxr/" + host.version + "/", "shared/Microsoft.NETCore.App/" + host.version + "/")
    selected = []
    apphost = None
    for file in host.runfiles_host.files.to_list():
        path = file.path.removeprefix(root)
        if path == template or (file.is_directory and template.startswith(path + "/")):
            apphost = file
        elif path in references or path.startswith(runtime) or (file.is_directory and any([
            name.startswith(path + "/")
            for name in references.keys() + list(runtime)
        ])):
            selected.append(file)
    if not apphost:
        return None

    # Select files inside declared SDK trees at execution. The helper itself
    # is portable, but its ReadyToRun references must come from the target SDK.
    def entry(file):
        path = file.path.removeprefix(root)
        if path in references or path.startswith(runtime):
            return json.encode({"source": file.path, "path": references.get(path, path)})
        return None

    payload = {f.basename: f for f in tc.runner_support.to_list() if f.basename in _RUNNER_PAYLOAD}
    payload["ArtifactTools.dll"] = tc.runner
    args, files = layout_args(ctx, [(file, name, None) for name, file in payload.items()])
    args.add_all(selected, map_each = entry, allow_closure = True)
    output = ctx.actions.declare_directory(ctx.label.name + ".launcher")
    compose_layout(ctx, output, args, files + selected, [], "MSBuildWindowsLauncherRuntime")
    return struct(template = apphost, template_path = root + template, directory = output, runtime_identifier = rid)

def _runtime_toolchain(ctx):
    sdk_host = ctx.attr.sdk_host[MSBuildRuntimeInfo] if ctx.attr.sdk_host else None
    return [platform_common.ToolchainInfo(
        runtime = ctx.attr.runtime[MSBuildRuntimeInfo],
        sdk_host = sdk_host,
        windows_launcher = windows_launcher_runtime(ctx, sdk_host) if sdk_host and sdk_host.runtime_identifier.startswith("win-") else None,
    )]

sdk_runtime_toolchain = rule(
    implementation = _runtime_toolchain,
    toolchains = ARTIFACT_TOOLCHAINS,
    attrs = {
        "runtime": attr.label(providers = [MSBuildRuntimeInfo], mandatory = True),
        "sdk_host": attr.label(providers = [MSBuildRuntimeInfo]),
    },
)

# The registration constrains both platforms. Its runtime dependency follows
# the same transition as the compilation SDK, including the archive producer.
sdk_native_runtime_toolchain = rule(
    implementation = _runtime_toolchain,
    toolchains = ARTIFACT_TOOLCHAINS,
    attrs = {
        "runtime": attr.label(providers = [MSBuildRuntimeInfo], cfg = "exec", mandatory = True),
        "sdk_host": attr.label(providers = [MSBuildRuntimeInfo], cfg = "exec"),
    },
)
