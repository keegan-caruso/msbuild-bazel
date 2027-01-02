"""SDK source producer shared by the public toolchain and qualification workspaces."""

load("@rules_msbuild//msbuild/private:sdk_layout_files.bzl", "sdk_layout_info")
load("@rules_msbuild//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")
load("@rules_msbuild//msbuild/source_native:native_action.bzl", "sdk_worker_action", "worker_attrs")
load("@rules_msbuild//msbuild/source_native:source_tools.bzl", "controller_action", "controller_attrs")
load("@rules_msbuild//msbuild/source_native:worker.bzl", "worker_constraints")

def declare_sdk_products(ctx):
    """Declare the installer roots and mode manifest common to VMR layouts.

    Args:
        ctx: VMR SDK rule context.

    Returns:
        The top-level product list and its installer metadata file.
    """
    root = ctx.label.name + "/"
    products = [ctx.actions.declare_file(root + file) for file in ["dotnet", "dnx", "LICENSE.txt", "ThirdPartyNotices.txt"]]
    products += [ctx.actions.declare_directory(root + directory) for directory in ["host", "shared", "sdk", "packs", "sdk-manifests", "templates", "library-packs", "metadata"]]
    modes = ctx.actions.declare_file(ctx.label.name + ".generated/sdk.modes")
    return products, modes

def _source_sdk(ctx):
    products, modes = declare_sdk_products(ctx)
    outputs = products + [modes]
    previous = {}
    reports = []
    groups = {}
    stages = {}
    assemble = None
    if ctx.files.stages:
        if len(ctx.files.stages) != 2:
            fail("The staged SDK requires runtime and compiler scripts")
        runtime, compiler = ctx.files.stages
        assemble = struct(script = compiler, component = "assemble")
        stages["runtime"] = struct(script = runtime, component = "runtime")
        for name in ["compiler", "aspnetcore"] + (["fsharp"] if ctx.attr.split_fsharp else []):
            component = "combined" if name == "compiler" and not ctx.attr.split_fsharp else name
            stages[name] = struct(script = compiler, component = component)
    elif ctx.attr.split_fsharp:
        fail("split_fsharp requires the staged SDK")

    for name, stage in stages.items():
        parts = [name, "fsharp"] if name == "compiler" and not ctx.attr.split_fsharp else [name]
        inputs = [] if name == "runtime" else [previous["runtime"]]
        if name == "aspnetcore":
            inputs.append(previous["compiler"])
        root = ctx.label.name + ".stages/" + name + "/"

        # The VMR's evaluated ASP.NET references partition compiler products.
        # SDK-only packages stay off the ASP.NET action's input list.
        products_for_stage = [name, "sdkdeps"] if name == "compiler" else [name]
        trees = {part: ctx.actions.declare_directory(root + part) for part in products_for_stage}
        report = ctx.actions.declare_file(root + "report.tar")
        sdk_worker_action(
            ctx,
            report,
            trees.values(),
            "SourceSdkComponent" + name.capitalize(),
            "Building VMR " + name + " dependencies",
            stage = stage,
            source_parts = [f for f in ctx.files.component_sources if f.basename.removesuffix(".tar") in parts],
            previous = inputs,
            # Only the split compiler and ASP.NET Core can overlap F#. Keep
            # F# and NativeAOT on the full build's path for identical metadata.
            scratch_key = name if ctx.attr.split_fsharp and name in ["compiler", "aspnetcore"] else "vmr",
        )
        groups["component_" + name] = depset(trees.values())
        previous.update(trees)
        reports.append(report)
    evidence = ctx.actions.declare_file(ctx.label.name + ".generated/result.tar")
    sdk_worker_action(
        ctx,
        evidence,
        outputs,
        "SourceSdkAssemble" if previous else "SourceSdkBuild",
        "Building the SDK from VMR components" if previous else "Building the .NET SDK and runtime from source on the Debian worker",
        stage = assemble,
        source_parts = [f for f in ctx.files.component_sources if not previous or f.basename == "windowsdesktop.tar"],
        previous = previous.values(),
    )
    groups.update(
        evidence = depset([evidence]),
        components = depset(previous.values()),
        profile = depset(reports + [evidence]),
    )
    groups.update(dotnet = depset([products[0]]), modes = depset([modes]))
    return [DefaultInfo(files = depset(products)), OutputGroupInfo(**groups), sdk_layout_info(products[0], products)]

_source_sdk_rule = rule(
    implementation = _source_sdk,
    attrs = {
        "_scratch": attr.label(default = Label("@rules_msbuild//msbuild/source_native:scratch.sh"), allow_single_file = True),
        "component_sources": attr.label(allow_files = [".tar"]),
        "split_fsharp": attr.bool(),
        "stages": attr.label_list(allow_files = [".sh"]),
        "sources": attr.label(allow_single_file = True, mandatory = True),
        "bootstrap": attr.label(allow_single_file = True, mandatory = True),
    } | worker_attrs(),
    toolchains = [SHELL_TOOLCHAIN],
)

def source_sdk(name, rid = "linux-arm64", **kwargs):
    """Build the VMR on a source worker matching the bootstrap SDK.

    Args:
        name: Target name.
        rid: Linux SDK and worker runtime identifier.
        **kwargs: Source inputs, stages and common rule attributes.
    """
    _source_sdk_rule(name = name, exec_compatible_with = worker_constraints("source_build", rid), **kwargs)

def _sdk_zstd(ctx):
    archive = ctx.actions.declare_file(ctx.label.name + ".tar.zst")
    provenance = ctx.actions.declare_file(ctx.label.name + ".provenance.json")
    controller_action(
        ctx,
        extra_tools = depset([ctx.executable.compressor]),
        inputs = [ctx.file.archive],
        outputs = [archive, provenance],
        arguments = ["sdk-zstd", ctx.executable.compressor.path, ctx.file.archive.path, archive.path, provenance.path],
        execution_requirements = {"block-network": "1"},
        mnemonic = "SourceSdkZstd",
    )
    return [DefaultInfo(files = depset([archive])), OutputGroupInfo(provenance = depset([provenance]))]

sdk_zstd = rule(
    implementation = _sdk_zstd,
    attrs = controller_attrs() | {
        "archive": attr.label(allow_single_file = [".tar.gz"], mandatory = True),
        "compressor": attr.label(executable = True, cfg = "exec", mandatory = True),
    },
)

def _sdk_layout(ctx):
    dotnet = ctx.actions.declare_file(ctx.label.name + "/dotnet")
    files = [dotnet] + [ctx.actions.declare_file(ctx.label.name + "/" + name) for name in ["dnx", "LICENSE.txt", "ThirdPartyNotices.txt"]]
    sdk_version = ctx.attr.sdk_version
    sdk_files = ctx.attr.sdk_files
    sdk_directories = ctx.attr.sdk_directories
    if bool(sdk_version) != bool(sdk_files or sdk_directories):
        fail("sdk_version and exact sdk_files/sdk_directories inventory must be supplied together")
    sdk_names = sdk_files + sdk_directories
    pack_names = ctx.attr.pack_names
    lean = ctx.attr.lean_format_exclusions
    for name in pack_names + sdk_names + lean + ([sdk_version] if sdk_version else []):
        if not name or name in [".", ".."]:
            fail("Expected a single SDK layout path component: " + name)
        for index in range(len(name)):
            if name[index] not in "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-":
                fail("Invalid SDK layout path component: " + name)
    if len(sdk_names) != len({name: True for name in sdk_names}):
        fail("SDK inventory names must be unique")
    if sdk_version:
        for name in ["DotnetTools", "FSharp"]:
            if name not in sdk_directories:
                fail("Split SDK inventory must include directory " + name)
        files += [ctx.actions.declare_file(ctx.label.name + "/sdk/" + sdk_version + "/" + name) for name in sdk_files]
    if len(pack_names) != len({name: True for name in pack_names}):
        fail("Pack names must be unique")
    for name in ctx.attr.native_aot_packs:
        if name not in pack_names:
            fail("NativeAOT packs must be declared in pack_names: " + name)
    shared = ["shared/Microsoft.NETCore.App", "shared/Microsoft.AspNetCore.App"] if ctx.attr.split_frameworks else ["shared"]
    sdk_root = "sdk/" + sdk_version + "/"
    sdk_paths = [sdk_root + name for name in sdk_directories] if sdk_version else ["sdk"]
    pack_paths = ["packs/" + name for name in pack_names] if pack_names else ["packs"]
    directory_names = ["host"] + shared + sdk_paths + ["sdk-manifests", "templates", "library-packs", "metadata"] + pack_paths
    directories = [ctx.actions.declare_directory(ctx.label.name + "/" + name) for name in directory_names]
    omitted = ["packs/" + name for name in ctx.attr.native_aot_packs]
    if sdk_version:
        omitted.append(sdk_root + "FSharp")
        if not ctx.attr.keep_dotnet_tools:
            omitted.append(sdk_root + "DotnetTools")

    # Keep empty directory roots in the inventory when omitting their contents.
    exclusions = []
    if ctx.attr.managed_only:
        if not sdk_version:
            fail("managed_only requires the pinned SDK inventory")
        exclusions = omitted
    if lean:
        if not (ctx.attr.managed_only and ctx.attr.split_frameworks and ctx.attr.keep_dotnet_tools and pack_names):
            fail("Lean extraction requires a split managed SDK with DotnetTools")
    managed_directories = [directory for name, directory in zip(directory_names, directories) if name not in omitted]
    host = directories[0]
    frameworks = directories[1:1 + len(shared)]
    args = ctx.actions.args()
    args.add_all([ctx.file.archive, dotnet.dirname, "split" if ctx.attr.split_frameworks else "full"], expand_directories = False)
    args.add_joined(pack_names, join_with = " ", omit_if_empty = False)
    args.add(sdk_version)
    args.add_joined(sdk_files, join_with = " ", omit_if_empty = False)
    args.add_joined(sdk_directories, join_with = " ", omit_if_empty = False)
    args.add_joined(exclusions, join_with = " ", omit_if_empty = False)
    args.add_joined(lean, join_with = " ", omit_if_empty = False)
    packages = []
    for target, destination in ctx.attr.packages.items():
        package = target[DefaultInfo].files.to_list()
        if len(package) != 1 or package[0].is_directory:
            fail("SDK overlay packages require one archive per label")
        packages.append(package[0])
        args.add_all([package[0], destination], expand_directories = False)
    layout_tools = []
    env = {}
    if ctx.file.archive.basename.endswith(".tar.zst"):
        if not ctx.executable.compressor:
            fail("A .tar.zst SDK requires a declared compressor")
        layout_tools.append(ctx.executable.compressor)
        env["SDK_ZSTD"] = ctx.executable.compressor.path
    elif ctx.executable.compressor:
        fail("A declared compressor is only valid for a .tar.zst SDK")
    controller_action(
        ctx,
        inputs = [ctx.file.archive] + packages,
        extra_tools = depset(layout_tools),
        outputs = files + directories,
        env = env,
        execution_requirements = {"block-network": "1"},
        arguments = ["sdk-layout", args],
        mnemonic = "SourceSdkLayout",
        progress_message = "Extracting the source-built .NET SDK for %{label}",
    )
    groups = {"dotnet": depset([dotnet]), "managed": depset(files + managed_directories)}
    if ctx.attr.split_frameworks:
        groups["core_runtime"] = depset([dotnet, host, frameworks[0]])
        if sdk_version and pack_names:
            # A dedicated .NETCore.App toolchain can omit whole framework
            # trees. Restore still probes the ASP.NET reference pack.
            excluded = omitted + ["shared/Microsoft.AspNetCore.App", "templates"]
            core = [d for name, d in zip(directory_names, directories) if name not in excluded]
            groups["core"] = depset(files + core)
    return [DefaultInfo(files = depset(files + directories)), OutputGroupInfo(**groups), sdk_layout_info(dotnet, files + directories)]

sdk_layout = rule(
    implementation = _sdk_layout,
    attrs = controller_attrs() | {
        "archive": attr.label(allow_single_file = [".tar.gz", ".tar.zst"], mandatory = True, cfg = "exec"),
        "compressor": attr.label(executable = True, cfg = "exec"),
        "packages": attr.label_keyed_string_dict(allow_files = [".nupkg"]),
        "split_frameworks": attr.bool(),
        "pack_names": attr.string_list(doc = "Exact pack directory inventory. Empty preserves the complete packs tree."),
        "native_aot_packs": attr.string_list(doc = "Pack directories omitted from the managed output group."),
        "keep_dotnet_tools": attr.bool(doc = "Retain DotnetTools for archives with Roslyn or SDK links into it."),
        "lean_format_exclusions": attr.string_list(doc = "Pinned dotnet-format entries to skip in the English-only console layout."),
        "managed_only": attr.bool(doc = "Skip optional compiler and NativeAOT payloads during extraction."),
        "sdk_version": attr.string(doc = "Version directory for the pinned SDK inventory."),
        "sdk_files": attr.string_list(doc = "Regular files directly under the SDK version directory."),
        "sdk_directories": attr.string_list(doc = "Directories directly under the SDK version directory."),
    },
)
