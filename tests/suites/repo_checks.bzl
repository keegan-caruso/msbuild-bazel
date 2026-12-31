"""Bazel-owned .NET warning/format checks, and release packaging."""

load("@rules_pkg//pkg:providers.bzl", "PackageFilesInfo")
load("@rules_pkg//pkg:tar.bzl", "pkg_tar")
load("@rules_shell//shell:sh_test.bzl", "sh_test")
load("@yq.bzl//yq:yq.bzl", "yq_test")
load("//msbuild/testing:internal.bzl", "DOTNET_ISOLATED_ENV", "MSBuildSdkLayoutInfo")

def dotnet_tool_check(name, tool):
    project = "//tools/%s:%s.csproj" % (tool, tool)
    sh_test(
        name = name,
        size = "medium",
        srcs = ["check_dotnet_project.sh"],
        args = ["$(rootpath @test_dotnet//:dotnet)", "$(rootpath %s)" % project],
        data = [project, "//tools/%s:sources" % tool, "@test_dotnet//:dotnet", "@test_dotnet//:files", "//:.editorconfig"],
    )

_METADATA = {
    "_metadata": attr.label(default = Label(":release_metadata"), allow_single_file = True, cfg = "exec"),
    "_sdk": attr.label(default = "@test_dotnet//:files", providers = [MSBuildSdkLayoutInfo], cfg = "exec"),
}

def _metadata(ctx, arguments, **kwargs):
    sdk = ctx.attr._sdk[MSBuildSdkLayoutInfo]
    ctx.actions.run(
        executable = sdk.dotnet,
        tools = depset([ctx.file._metadata], transitive = [sdk.host_runtime]),
        arguments = [ctx.file._metadata.path + "/Release.dll"] + arguments,
        env = DOTNET_ISOLATED_ENV,
        **kwargs,
    )


_TAR = dict(
    extension = "tar.gz",
    mtime = 0,
    portable_mtime = False,
    mode = "0644",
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
    _metadata(
        ctx,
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
    attrs = _METADATA | {
        "version": attr.string(mandatory = True),
        "archive": attr.label(allow_single_file = True, mandatory = True),
        "module_file": attr.label(allow_single_file = True, mandatory = True),
        "metadata": attr.label(allow_single_file = True, mandatory = True),
        "presubmit": attr.label(allow_single_file = True, mandatory = True),
    },
)

def _release_bundle_impl(ctx):
    output = ctx.actions.declare_directory(ctx.label.name)
    arguments = ["bundle", output.path] + [f.path for f in ctx.files.archives]
    _metadata(
        ctx,
        arguments = arguments,
        inputs = ctx.files.archives,
        outputs = [output],
        mnemonic = "MSBuildReleaseChecksums",
    )
    return [DefaultInfo(files = depset([output]))]

_release_bundle = rule(
    implementation = _release_bundle_impl,
    attrs = _METADATA | {
        "archives": attr.label_list(mandatory = True),
    },
)

def _bundle_test(name, bundle, command, args = [], data = [], tags = []):
    sh_test(
        name = name,
        size = "small",
        srcs = ["run_tool.sh"],
        args = [
            "$(rootpath @test_dotnet//:dotnet)",
            "$(rootpath :release_metadata)/Release.dll",
            command,
            "$(rootpath :%s)" % bundle,
        ] + args,
        data = [":" + bundle, ":release_metadata", "@test_dotnet//:dotnet", "@test_dotnet//:files"] + data,
        tags = tags,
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
    archive = dict(_TAR, create_parents = False, tags = tags)
    pkg_tar(
        name = name + "_source",
        srcs = [":" + name + "_files"],
        out = prefix + ".tar.gz",
        package_dir = root,
        **archive,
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
        **archive,
    )
    _release_bundle(name = name, archives = [":" + name + "_source", ":" + name + "_registry"], tags = tags)

    _bundle_test(
        name + "_contents_test",
        name,
        "check-source",
        args = [version, "$(rootpaths :%s_files)" % name],
        data = [":" + name + "_files", ":" + name + "_registry_files"],
    )
    yq_test(
        name = name + "_presubmit_test",
        file1 = presubmit,
        file2 = "//:.bazelversion",
        filter1 = "[.tasks.public_api.bazel, .bcr_test_module.tasks.layout.bazel, .bcr_test_module.module_path]",
        filter2 = '[., ., ".bcr/smoke"]',
    )
    native.test_suite(
        name = name + "_test",
        tests = [":" + name + "_contents_test", ":" + name + "_presubmit_test"],
    )
