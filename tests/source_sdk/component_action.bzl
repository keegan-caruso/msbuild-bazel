"""Qualification component actions with explicit transitive output bundles."""

load(":source_action.bzl", "NativeDriverInfo", "native_driver")

ComponentInfo = provider("Own and transitive upstream component output archives.", fields = ["archives"])

def _component(ctx):
    driver = ctx.attr.driver[NativeDriverInfo]
    dependencies = depset(transitive = [dep[ComponentInfo].archives for dep in ctx.attr.deps])
    output = ctx.actions.declare_file(ctx.label.name + ".generated/" + ("sdk.tar.gz" if ctx.attr.sdk_product else "component.tar"))
    evidence = ctx.actions.declare_file(ctx.label.name + ".generated/result.tar")
    sdk_files = []
    sdk_directories = []
    if ctx.attr.sdk_archive:
        sdk_files = [ctx.actions.declare_file(ctx.label.name + ".layout/" + name) for name in ["dotnet", "dnx", "LICENSE.txt", "ThirdPartyNotices.txt"]]
        sdk_directories = [ctx.actions.declare_directory(ctx.label.name + ".layout/" + name) for name in ["host", "shared", "sdk", "packs", "sdk-manifests", "templates", "library-packs", "metadata"]]
    arguments = [driver.directory.path + "/Driver.dll", ctx.file.sandbox.path, ctx.file.native_tools.path, ctx.file.sources.path, "/source/build-native.sh", evidence.path, output.path, "--bootstrap", ctx.file.bootstrap.path, "--script-file", ctx.file.script.path]
    if ctx.attr.sdk_archive:
        arguments.extend(["--sdk-archive", ctx.attr.sdk_archive, "--sdk-layout", sdk_files[0].dirname])
    for dependency in dependencies.to_list():
        arguments.extend(["--dependency", dependency.path])
    if ctx.attr.system_bwrap:
        arguments.append("--system-bwrap")
    ctx.actions.run(
        executable = driver.runtime.directory.path + "/dotnet",
        arguments = arguments,
        inputs = depset([driver.directory, ctx.file.sandbox, ctx.file.native_tools, ctx.file.sources, ctx.file.bootstrap, ctx.file.script], transitive = [driver.runtime.files, dependencies]),
        outputs = [output, evidence] + sdk_files + sdk_directories,
        mnemonic = "SourceComponentBuild",
        execution_requirements = {"no-sandbox": "1", "no-remote-exec": "1", "block-network": "1"},
        env = {"LANG": "C.UTF-8"},
    )
    providers = [DefaultInfo(files = depset([output])), OutputGroupInfo(driver = depset([driver.directory]), evidence = depset([evidence]), sdk_layout = depset(sdk_files + sdk_directories), dotnet = depset(sdk_files[:1]))]
    if not ctx.attr.sdk_product:
        providers.append(ComponentInfo(archives = depset([output], transitive = [dependencies])))
    return providers

source_component = rule(
    implementation = _component,
    attrs = {
        "driver": attr.label(providers = [NativeDriverInfo], cfg = "exec", mandatory = True),
        "deps": attr.label_list(providers = [ComponentInfo]),
        "sandbox": attr.label(allow_single_file = True, mandatory = True),
        "native_tools": attr.label(allow_single_file = True, mandatory = True),
        "sources": attr.label(allow_single_file = True, mandatory = True),
        "bootstrap": attr.label(allow_single_file = True, mandatory = True),
        "script": attr.label(allow_single_file = True, mandatory = True),
        "sdk_archive": attr.string(),
        "sdk_product": attr.bool(),
        "system_bwrap": attr.bool(),
    },
)

def _sdk_component_layout(ctx):
    outputs = ctx.attr.component[OutputGroupInfo]
    if len(outputs.dotnet.to_list()) != 1:
        fail("Expected one declared SDK dotnet output")
    return [DefaultInfo(files = outputs.sdk_layout), OutputGroupInfo(dotnet = outputs.dotnet)]

sdk_component_layout = rule(
    implementation = _sdk_component_layout,
    attrs = {"component": attr.label(providers = [ComponentInfo], cfg = "exec", mandatory = True)},
)

def _package_archive(ctx):
    output = ctx.actions.declare_file(ctx.label.name + ".nupkg")
    ctx.actions.run_shell(
        inputs = [ctx.file.component],
        outputs = [output],
        arguments = [ctx.file.component.path, ctx.attr.member, output.path],
        command = 'tar -xOf "$1" -- "$2" > "$3"',
        mnemonic = "SourceComponentPackage",
    )
    return [DefaultInfo(files = depset([output]))]

component_package = rule(
    implementation = _package_archive,
    attrs = {
        "component": attr.label(allow_single_file = [".tar"], mandatory = True),
        "member": attr.string(mandatory = True),
    },
)

def sdk_components(name, graph, driver_sdk, driver_project, driver_source, sandbox, native_tools, bootstrap, exec_compatible_with, system_bwrap = False):
    """Create one reusable action per repository and export the SDK archive."""
    native_driver(
        name = name + "_controller",
        driver_sdk = driver_sdk,
        driver_project = driver_project,
        driver_source = driver_source,
        exec_compatible_with = exec_compatible_with,
    )
    for repo, deps in graph.items():
        source_component(
            name = name if repo == "sdk" else "component_" + repo,
            driver = ":" + name + "_controller",
            deps = [":component_" + dep for dep in deps],
            sources = "component_" + repo + ".tar",
            script = "component_" + repo + ".sh",
            sandbox = sandbox,
            native_tools = native_tools,
            bootstrap = bootstrap,
            sdk_product = repo == "sdk",
            system_bwrap = system_bwrap,
            exec_compatible_with = exec_compatible_with,
        )
