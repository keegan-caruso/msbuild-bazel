"""ProjectSync for the pinned Linux runtime, without publishing into the source tree."""

load("//msbuild/private:defaults.bzl", "DOTNET_ISOLATED_ENV", "SyncProfileSettingInfo", "graph_resources", "sync_profile_env")
load("//msbuild/private:providers.bzl", "MSBuildPackageLockInfo")

_SDK = Label("//msbuild:toolchain_type")
_ROOT = ["Directory.Build.props", "Directory.Build.targets", "global.json"]
_BUILD = _ROOT + [".editorconfig", "THIRD-PARTY-NOTICES.TXT"]
_TREES = ["restore/src", "restore/eng", "build/src", "build/eng"]

def _sync(ctx):
    tc = ctx.toolchains[_SDK]
    lock = ctx.attr.packages[MSBuildPackageLockInfo]
    runner = ctx.file._runner
    if not lock.archive_by_directory:
        fail("Runtime sync requires canonical locked NuGet archives")
    contract = ctx.actions.declare_file("graph.generated.json")
    trees = {name: ctx.actions.declare_directory(name) for name in _TREES}
    request = ctx.actions.declare_file(ctx.label.name + ".json")
    ctx.actions.write(request, json.encode({
        "Archive": ctx.file.archive.path,
        "Revision": ctx.attr.revision,
        "Version": ctx.attr.version,
        "Recipe": ctx.file.recipe.path,
        "Common": ctx.file._common.path,
        "Outputs": ctx.file.outputs.path,
        "Overlay": {file.owner.name: file.path for file in ctx.files.overlay},
        "Packages": [
            {
                "Id": row["id"],
                "Version": row["version"],
                "Runfile": lock.archive_by_directory[row["directory"]].path,
                "Archive": True,
            }
            for row in lock.rows
        ],
        "Contract": contract.path,
        "RestoreRoot": _ROOT,
        "BuildRoot": _BUILD,
        "Trees": {name: tree.path for name, tree in trees.items()},
    }))
    ctx.actions.run(
        mnemonic = "RuntimeGraphSync",
        progress_message = "Synchronizing standalone runtime %s" % ctx.label,
        executable = tc.dotnet,
        arguments = [runner.path + "/ProjectSync.dll", "runtime-sync", tc.dotnet.dirname + "/sdk/" + tc.sdk_version, request.path],
        inputs = depset(
            [request, runner, ctx.file.archive, ctx.file.recipe, ctx.file.outputs, ctx.file._common] + ctx.files.overlay,
            transitive = [tc.sdk, lock.archives, lock.validations],
        ),
        outputs = [contract] + trees.values(),
        env = DOTNET_ISOLATED_ENV | {"DOTNET_MULTILEVEL_LOOKUP": "0"} | sync_profile_env(ctx),
        execution_requirements = {"block-network": "1"},
        resource_set = graph_resources,
    )
    return [
        DefaultInfo(files = depset([contract])),
        OutputGroupInfo(**{name.replace("/", "_"): depset([tree]) for name, tree in trees.items()}),
    ]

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
        Root files and directory mappings for each graph action.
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
    return struct(
        restore = _ROOT,
        build = _BUILD,
        restore_paths = {":restore_src": "src", ":restore_eng": "eng"},
        build_paths = {":build_src": "src", ":build_eng": "eng"},
    )
