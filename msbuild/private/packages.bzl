"""Locked NuGet extraction and package closures."""

load("//msbuild/private:artifact_tools.bzl", "ARTIFACT_TOOLCHAINS", "artifact_action")
load(":providers.bzl", "MSBuildPackageInfo", "MSBuildPackageLockInfo")

_LockedArchiveInfo = provider("Validation request for one locked archive without package dependencies.", fields = ["request", "archive"])

def package_archive_staging(file):
    """Pair an archive File with its validated private Restore destination.

    Args:
        file: Declared NuGet archive.

    Returns:
        Immutable source File and private feed destination pair.
    """
    destination = ".package-source/" + file.basename
    if "\n" in destination or "\r" in destination:
        fail("Line break in graph staging path: " + repr(destination))
    return (file, destination)

def _package(ctx, generated = False):
    output = ctx.actions.declare_directory(ctx.label.name + ".package")
    request = ctx.actions.declare_file(ctx.label.name + ".package.json")
    validation = ctx.actions.declare_file(ctx.label.name + ".validated.json")
    spec = {"id": ctx.attr.package_id, "version": ctx.attr.version, "archive": ctx.file.archive.path, "contentHash": "" if generated else ctx.attr.content_hash, "archiveSha256": "" if generated else ctx.attr.archive_sha256}
    ctx.actions.write(request, json.encode(dict(spec, generated = generated, output = output.path, validationOutput = validation.path)))
    artifact_action(
        ctx,
        arguments = ["extract", request.path],
        inputs = [ctx.file.archive, request],
        outputs = [output, validation],
        mnemonic = "MSBuildNugetExtract",
        env = {"LANG": "en_US.UTF-8"},
        execution_requirements = {"block-network": "1"},
    )
    dependencies = [dep[MSBuildPackageInfo] for dep in ctx.attr.deps]
    rows = depset([struct(id = ctx.attr.package_id, version = ctx.attr.version, directory = output, archive = ctx.file.archive)], transitive = [dep.rows for dep in dependencies], order = "preorder")
    files = depset([output], transitive = [dep.files for dep in dependencies])
    providers = [DefaultInfo(files = files), MSBuildPackageInfo(
        id = ctx.attr.package_id,
        version = ctx.attr.version,
        directory = output,
        rows = rows,
        files = files,
        archives = depset([ctx.file.archive], transitive = [dep.archives for dep in dependencies]),
        archive_staging = depset([package_archive_staging(ctx.file.archive)], transitive = [dep.archive_staging for dep in dependencies]),
        validations = depset([validation], transitive = [dep.validations for dep in dependencies]),
    )]

    if not generated and not ctx.attr.deps:
        providers.append(_LockedArchiveInfo(request = spec, archive = ctx.file.archive))
    return providers

msbuild_nuget_package = rule(implementation = _package, attrs = {
    "package_id": attr.string(mandatory = True),
    "version": attr.string(mandatory = True),
    "archive": attr.label(allow_single_file = [".nupkg"], mandatory = True),
    "content_hash": attr.string(mandatory = True),
    "archive_sha256": attr.string(mandatory = True),
    "deps": attr.label_list(providers = [MSBuildPackageInfo]),
}, toolchains = ARTIFACT_TOOLCHAINS)

def _generated_package(ctx):
    if ctx.file.archive.is_source:
        fail("Generated NuGet packages must be Bazel action outputs; use msbuild_nuget_package for acquired archives")
    return _package(ctx, generated = True)

msbuild_generated_nuget_package = rule(implementation = _generated_package, attrs = {
    "package_id": attr.string(mandatory = True),
    "version": attr.string(mandatory = True),
    "archive": attr.label(allow_single_file = [".nupkg"], mandatory = True),
    "deps": attr.label_list(providers = [MSBuildPackageInfo]),
}, toolchains = ARTIFACT_TOOLCHAINS)

def _package_union(infos, allow_multiple_versions = False):
    rows = {}

    # Ordinary locks validate the shared closure once, including overlapping
    # roots. Multi-version locks must also reject conflicting IDs within each
    # selected root while permitting distinct versions across independent roots.
    closures = [info.rows for info in infos] if allow_multiple_versions else [depset(transitive = [info.rows for info in infos], order = "preorder")]
    for selected in closures:
        closure = {}
        for item in selected.to_list():
            identity = item.id.lower()
            if allow_multiple_versions:
                if identity in closure and closure[identity] != item:
                    fail("Conflicting locked package: " + item.id)
                closure[identity] = item
            key = identity + ("/" + item.version.lower() if allow_multiple_versions else "")
            row = {"id": item.id, "version": item.version, "directory": item.directory.path, "file": item.directory, "archive": item.archive}
            if key in rows and rows[key] != row:
                fail("Conflicting package set: " + key)
            rows[key] = row
    return rows.values(), depset(transitive = [info.files for info in infos])

def _package_dependencies(ctx):
    package = ctx.attr.package[MSBuildPackageInfo]
    dependencies = [package] + [dep[MSBuildPackageInfo] for dep in ctx.attr.deps]
    files = depset(transitive = [dep.files for dep in dependencies])
    return [DefaultInfo(files = files), MSBuildPackageInfo(
        id = package.id,
        version = package.version,
        directory = package.directory,
        rows = depset(transitive = [dep.rows for dep in dependencies], order = "preorder"),
        files = files,
        archives = depset(transitive = [dep.archives for dep in dependencies]),
        archive_staging = depset(transitive = [dep.archive_staging for dep in dependencies]),
        validations = depset(transitive = [dep.validations for dep in dependencies]),
    )]

msbuild_nuget_dependencies = rule(implementation = _package_dependencies, attrs = {
    "package": attr.label(providers = [MSBuildPackageInfo], mandatory = True),
    "deps": attr.label_list(providers = [MSBuildPackageInfo]),
})

def _package_lock(ctx):
    dependencies = [dep[MSBuildPackageInfo] for dep in ctx.attr.packages]
    rows, files = _package_union(dependencies, allow_multiple_versions = ctx.attr.allow_multiple_versions)
    return [DefaultInfo(files = files), MSBuildPackageLockInfo(rows = rows, files = files, archives = depset(transitive = [dep.archives for dep in dependencies]), archive_staging = depset(transitive = [dep.archive_staging for dep in dependencies]), validations = depset(transitive = [dep.validations for dep in dependencies]))]

msbuild_package_lock = rule(implementation = _package_lock, attrs = {
    "packages": attr.label_list(providers = [MSBuildPackageInfo]),
    "allow_multiple_versions": attr.bool(default = False, doc = "Allow configured graph nodes to use distinct versions of a package ID."),
})

def is_inventory_repo(name):
    """Recognize repositories created by the pinned Bazel's NuGet and SDK extensions."""
    owner = Label("//msbuild:nuget.bzl").repo_name
    return name.startswith(owner + "+nuget+") or name.startswith(owner + "+dotnet+")

# Bzlmod inventories are flat and closed. Graph actions consume archives and
# validation receipts for legacy or local packages. Expansion remains on demand.
def _nuget_inventory(ctx):
    infos = [target[MSBuildPackageInfo] for target in ctx.attr.packages]
    rows, files = _package_union(infos, allow_multiple_versions = True)
    archives = depset(transitive = [info.archives for info in infos])
    validations = []
    if ctx.attr.validated_http_files:
        # Version 2 validates the contents at update. Only the sibling http_file
        # repositories from this extension verify those exact bytes at fetch.
        if not is_inventory_repo(ctx.label.repo_name) or ctx.label.package or ctx.label.name != "packages":
            fail("Expected a verified NuGet http_file archive inventory")
        for row in rows:
            archive = row["archive"]
            name = row["id"].lower() + "__" + row["version"].lower()
            expected = ctx.label.repo_name + "_" + name
            if (not archive.is_source or archive.owner.repo_name != expected or
                archive.owner.package != "file" or archive.basename != (row["id"] + "." + row["version"] + ".nupkg").lower()):
                fail("Expected a verified NuGet http_file archive for " + name)
    elif infos:
        request = ctx.actions.declare_file(ctx.label.name + ".archives.json")
        validation = ctx.actions.declare_file(ctx.label.name + ".validated.json")
        ctx.actions.write(request, json.encode([target[_LockedArchiveInfo].request for target in ctx.attr.packages]))
        artifact_action(
            ctx,
            arguments = ["validate-packages", request.path, validation.path],
            inputs = [request],
            transitive = [archives],
            outputs = [validation],
            mnemonic = "MSBuildNugetValidate",
            env = {"LANG": "en_US.UTF-8"},
            execution_requirements = {"block-network": "1"},
        )
        validations.append(validation)

    # Only canonical feed names can go directly to the disposable Restore.
    by_directory = {target[MSBuildPackageInfo].directory.path: target[_LockedArchiveInfo].archive for target in ctx.attr.packages}
    canonical = all([by_directory[row["directory"]].basename == (row["id"] + "." + row["version"] + ".nupkg").lower() for row in rows])
    return [
        DefaultInfo(files = files),
        MSBuildPackageLockInfo(
            rows = rows,
            files = files,
            archives = archives,
            archive_staging = depset(transitive = [info.archive_staging for info in infos]),
            validations = depset(validations),
            archive_by_directory = by_directory if canonical else None,
        ),
    ]

nuget_inventory = rule(
    implementation = _nuget_inventory,
    attrs = {
        "packages": attr.label_list(providers = [MSBuildPackageInfo, _LockedArchiveInfo]),
        "validated_http_files": attr.bool(),
    },
    # Every nonempty inventory already requires the SDK through its packages.
    toolchains = ARTIFACT_TOOLCHAINS,
)
