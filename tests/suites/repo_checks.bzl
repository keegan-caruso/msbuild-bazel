"""Bazel-owned .NET warning/format checks, and release packaging."""

load("@rules_pkg//pkg:providers.bzl", "PackageFilesInfo")
load("@rules_pkg//pkg:tar.bzl", "pkg_tar")
load("@rules_shell//shell:sh_test.bzl", "sh_test")
load("//msbuild/testing:defs.bzl", "DOTNET_ISOLATED_ENV")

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

_METADATA = attr.label(default = Label(":release_metadata"), executable = True, cfg = "exec")


_TAR = dict(
    extension = "tar.gz",
    mtime = 0,
    portable_mtime = False,
    stamp = 0,
)

def _mapped_files(files):
    return [
        DefaultInfo(files = depset(files.values())),
        PackageFilesInfo(dest_src_map = files, attributes = {}),
    ]

def _source_files_impl(ctx):
    files = {file.short_path: file for file in ctx.files.srcs}
    files["BUILD.bazel"] = files.pop(".bcr/release.BUILD")
    ignore = ctx.actions.declare_file(ctx.label.name + "/.bazelignore")
    ctx.actions.write(ignore, ".bcr/smoke\n")
    files[".bazelignore"] = ignore
    return _mapped_files(files)

_source_files = rule(
    implementation = _source_files_impl,
    attrs = {"srcs": attr.label_list(allow_files = True)},
)

def _registry_files_impl(ctx):
    source = ctx.actions.declare_file(ctx.label.name + "/source.json")
    version = ctx.attr.version
    ctx.actions.run(
        executable = ctx.executable._metadata,
        arguments = ["source", source.path, version, ctx.file.archive.path],
        inputs = [ctx.file.archive],
        outputs = [source],
        mnemonic = "MSBuildRegistryIntegrity",
    )
    prefix = "modules/rules_msbuild/" + version + "/"
    return _mapped_files({
        "modules/rules_msbuild/metadata.json": ctx.file.metadata,
        prefix + "MODULE.bazel": ctx.file.module_file,
        prefix + "presubmit.yml": ctx.file.presubmit,
        prefix + "source.json": source,
    })

_registry_files = rule(
    implementation = _registry_files_impl,
    attrs = {
        "version": attr.string(mandatory = True),
        "archive": attr.label(allow_single_file = True, mandatory = True),
        "module_file": attr.label(allow_single_file = True, mandatory = True),
        "metadata": attr.label(allow_single_file = True, mandatory = True),
        "presubmit": attr.label(allow_single_file = True, mandatory = True),
        "_metadata": _METADATA,
    },
)

def _release_bundle_impl(ctx):
    output = ctx.actions.declare_directory(ctx.label.name)
    arguments = ["bundle", output.path] + [f.path for f in ctx.files.archives]
    ctx.actions.run(
        executable = ctx.executable._metadata,
        arguments = arguments,
        inputs = ctx.files.archives,
        outputs = [output],
        mnemonic = "MSBuildReleaseChecksums",
    )
    return [DefaultInfo(files = depset([output]))]

_release_bundle = rule(
    implementation = _release_bundle_impl,
    attrs = {
        "archives": attr.label_list(mandatory = True),
        "_metadata": _METADATA,
    },
)

def release_bundle(name, srcs, module_file, metadata, presubmit, tags = []):
    """Package the public rules and registry entry for the current module.

    Args:
        name: Directory containing both archives and SHA256SUMS.
        srcs: Source distribution inputs including the replacement root BUILD.
        module_file: Registry copy of MODULE.bazel.
        metadata: Registry module metadata.
        presubmit: Registry smoke test declaration.
        tags: Tags for the bundle and intermediate targets.
    """
    version = native.module_version()
    root = "rules_msbuild-" + version
    prefix = name + ".archives/" + root
    _source_files(name = name + "_files", srcs = srcs, tags = tags)
    pkg_tar(
        name = name + "_source",
        srcs = [":" + name + "_files"],
        out = prefix + ".tar.gz",
        package_dir = root,
        create_parents = False,
        mode = "0644",
        tags = tags,
        **_TAR,
    )
    _registry_files(
        name = name + "_registry_files",
        archive = ":" + name + "_source",
        version = version,
        module_file = module_file,
        metadata = metadata,
        presubmit = presubmit,
        tags = tags,
    )
    pkg_tar(
        name = name + "_registry",
        srcs = [":" + name + "_registry_files"],
        out = prefix + "-bcr.tar.gz",
        mode = "0644",
        create_parents = False,
        tags = tags,
        **_TAR,
    )
    _release_bundle(name = name, archives = [":" + name + "_source", ":" + name + "_registry"], tags = tags)
