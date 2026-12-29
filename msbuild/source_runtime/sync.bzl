"""ProjectSync for the pinned Linux runtime, without publishing into the source tree."""

load("//msbuild/private:defaults.bzl", "DOTNET_ISOLATED_ENV", "SyncProfileSettingInfo", "graph_resources", "sync_profile_env")
load("//msbuild/private:providers.bzl", "MSBuildPackageLockInfo")

_SDK = Label("//msbuild:toolchain_type")
_ROOT = ["Directory.Build.props", "Directory.Build.targets", "global.json"]
_BUILD = _ROOT + [".editorconfig", "THIRD-PARTY-NOTICES.TXT"]
_TREES = ["restore/src", "restore/eng", "build/src", "build/eng"]

def _package_json(row):
    package_id, version, file = row
    return json.encode({"Id": package_id, "Version": version, "Runfile": file.path, "Archive": True})

def _write_request(ctx, output, request, packages):
    content = ctx.actions.args()
    content.set_param_file_format("multiline")
    content.add(json.encode(request)[:-1] + ',"Packages":[')
    content.add_joined(packages, map_each = _package_json, join_with = ",", expand_directories = False)
    content.add("]}")
    ctx.actions.write(output, content)

def _sync(ctx):
    tc = ctx.toolchains[_SDK]
    lock = ctx.attr.packages[MSBuildPackageLockInfo]
    runner = ctx.file._runner
    if not lock.archive_by_directory:
        fail("Runtime sync requires canonical locked NuGet archives")
    contract = ctx.actions.declare_file("graph.generated.json")
    trees = {name: ctx.actions.declare_directory("projected/" + name) for name in _TREES}
    root_files = {name: ctx.actions.declare_file("projected/root/" + name) for name in _BUILD}
    config = ctx.actions.declare_file("projected/root/NuGet.config")
    inventory = ctx.actions.declare_file("projected/inventory.json")
    assembly = runner.path + "/ProjectSync.dll"
    sdk = tc.dotnet.dirname + "/sdk/" + tc.sdk_version
    env = DOTNET_ISOLATED_ENV | {"DOTNET_MULTILEVEL_LOOKUP": "0"} | sync_profile_env(ctx)
    tool_inputs = [runner, ctx.file.recipe, ctx.file.outputs, ctx.file._common]
    dependencies = [tc.sdk, lock.archives, lock.validations]
    product = {
        "Version": ctx.attr.version,
        "Recipe": ctx.file.recipe.path,
        "Common": ctx.file._common.path,
        "Outputs": ctx.file.outputs.path,
    }
    packages = [(row["id"], row["version"], lock.archive_by_directory[row["directory"]]) for row in lock.rows]
    projection = ctx.actions.declare_file(ctx.label.name + ".projection.json")
    roots = {name: file.path for name, file in root_files.items()}
    _write_request(ctx, projection, product | {
        "Archive": ctx.file.archive.path,
        "Revision": ctx.attr.revision,
        "Overlay": {file.owner.name: file.path for file in ctx.files.overlay},
        "RestoreRoot": _ROOT,
        "BuildRoot": _BUILD,
        "Trees": {name: tree.path for name, tree in trees.items()},
        "RootFiles": roots,
        "Config": config.path,
        "Inventory": inventory.path,
    }, packages)
    ctx.actions.run(
        mnemonic = "RuntimeSourceProjection",
        progress_message = "Projecting standalone runtime sources %s" % ctx.label,
        executable = tc.dotnet,
        arguments = [assembly, "runtime-project", sdk, projection.path],
        inputs = depset(tool_inputs + [projection, ctx.file.archive] + ctx.files.overlay, transitive = dependencies),
        outputs = trees.values() + root_files.values() + [config, inventory],
        env = env,
        execution_requirements = {"block-network": "1"},
        resource_set = graph_resources,
    )

    # Qualification is keyed only on the projected Build closure and checked inventory.
    build_trees = {name: trees["build/" + name] for name in ["src", "eng"]}
    request = ctx.actions.declare_file(ctx.label.name + ".json")
    _write_request(ctx, request, product | {
        "Contract": contract.path,
        "Trees": {name: tree.path for name, tree in build_trees.items()},
        "RootFiles": roots,
        "Config": config.path,
        "Inventory": inventory.path,
    }, packages)
    ctx.actions.run(
        mnemonic = "RuntimeGraphSync",
        progress_message = "Synchronizing standalone runtime %s" % ctx.label,
        executable = tc.dotnet,
        arguments = [assembly, "runtime-qualify", sdk, request.path],
        inputs = depset(tool_inputs + [request, config, inventory] + root_files.values() + build_trees.values(), transitive = dependencies),
        outputs = [contract],
        env = env,
        execution_requirements = {"block-network": "1"},
        resource_set = graph_resources,
    )
    groups = {name.replace("/", "_"): depset([tree]) for name, tree in trees.items()}
    groups.update({_root_group(name): depset([file]) for name, file in root_files.items()})
    return [
        DefaultInfo(files = depset([contract])),
        OutputGroupInfo(
            root_files = depset(root_files.values() + [config]),
            projection_inventory = depset([inventory]),
            **groups,
        ),
    ]

def _root_group(path):
    return "projected_root_" + path.replace(".", "_").replace("-", "_")

_runtime_sync = rule(
    implementation = _sync,
    toolchains = [_SDK],
    attrs = {
        "archive": attr.label(allow_single_file = True, mandatory = True),
        "revision": attr.string(mandatory = True),
        "version": attr.string(mandatory = True),
        "overlay": attr.label_list(allow_files = True),
        "packages": attr.label(providers = [MSBuildPackageLockInfo], mandatory = True),
        "recipe": attr.label(allow_single_file = True, mandatory = True),
        "outputs": attr.label(allow_single_file = True, mandatory = True),
        "_common": attr.label(default = Label(":mappings.json"), allow_single_file = True),
        "_runner": attr.label(default = Label("//tools/ProjectSync:runner"), cfg = "exec", allow_single_file = True),
        "_sync_profile_setting": attr.label(default = Label("//msbuild:sync_profile"), providers = [SyncProfileSettingInfo]),
    },
)

def runtime_sync(name, prefix, source, platform, overlay, packages, constraints):
    """Declare the contract and separate Restore and Build source trees.

    Args:
        name: Contract target.
        prefix: Runtime repository prefix.
        source: Runtime version and revision pin.
        platform: Target RID.
        overlay: Project locks, config and patched files.
        packages: Closed package inventory.
        constraints: Linux ARM64 execution and target constraints.

    Returns:
        Logical paths for each graph action's file and directory inputs.
    """
    metadata = ":" + source["version"] + "/" + platform + "/"
    _runtime_sync(
        name = name,
        archive = "@" + prefix + "_native//:source_archive",
        revision = source["revision"],
        version = source["version"],
        overlay = overlay,
        packages = packages,
        recipe = Label(metadata + "mappings.json"),
        outputs = Label(metadata + "outputs.json"),
        target_compatible_with = constraints,
        exec_compatible_with = constraints,
    )
    for tree in _TREES:
        group = tree.replace("/", "_")
        native.filegroup(name = group, srcs = [":" + name], output_group = group)
    for path in _BUILD:
        group = _root_group(path)
        native.filegroup(name = group, srcs = [":" + name], output_group = group)
    return struct(
        restore_paths = {":restore_src": "src", ":restore_eng": "eng"} | {":" + _root_group(path): path for path in _ROOT},
        build_paths = {":build_src": "src", ":build_eng": "eng"} | {":" + _root_group(path): path for path in _BUILD},
    )
