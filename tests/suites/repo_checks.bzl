"""Bazel-owned .NET warning/format checks, Native AOT publishing, and release packaging."""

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

def _native_tools_publish_impl(ctx):
    binaries = ctx.actions.declare_directory(ctx.label.name + "/bin")
    licenses = ctx.actions.declare_directory(ctx.label.name + "/licenses")
    rid = ctx.actions.declare_file(ctx.label.name + "/RID")
    sums = ctx.actions.declare_file(ctx.label.name + "/SHA256SUMS")
    dotnet = ctx.attr._sdk[MSBuildSdkLayoutInfo].dotnet
    packages = ctx.files.packages
    if ctx.attr.packages and not packages:
        fail("Native tools require a nonempty package feed when packages is specified")
    sources = depset(ctx.files.projects + ctx.files.srcs).to_list()
    ctx.actions.run_shell(
        inputs = sources + ctx.files.license_files + packages,
        tools = depset([dotnet], transitive = [ctx.attr._sdk[DefaultInfo].files]),
        # The Unix AOT targets spawn sh, clang and the host linker.
        env = DOTNET_ISOLATED_ENV | ({} if dotnet.extension == "exe" else {"PATH": "/usr/bin:/bin"}),
        outputs = [binaries, licenses, rid],
        arguments = [
            dotnet.path,
            rid.dirname,
            str(len(sources)),
            str(len(packages)),
            str(len(ctx.files.license_files)),
        ] + [f.path for f in sources + packages + ctx.files.license_files] + [p.path for p in ctx.files.projects],
        command = """set -euo pipefail
dotnet="$PWD/$1"
output="$PWD/$2"
source_count="$3"
package_count="$4"
license_count="$5"
shift 5
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
export DOTNET_ROOT="$(dirname "$dotnet")"
export DOTNET_CLI_HOME="$scratch" HOME="$scratch" TMPDIR="$scratch"
export DOTNET_MULTILEVEL_LOOKUP=0 NUGET_PACKAGES="$scratch/packages"
mkdir -p "$output/bin" "$output/licenses" "$scratch/work"
for ((i = 0; i < source_count; ++i)); do
    mkdir -p "$scratch/work/$(dirname "$1")"
    cp -L "$1" "$scratch/work/$1"
    shift
done
mkdir "$scratch/feed"
for ((i = 0; i < package_count; ++i)); do
    cp -L "$1" "$scratch/feed/"
    shift
done
licenses=()
for ((i = 0; i < license_count; ++i)); do
    licenses+=("$PWD/$1")
    shift
done
restore_args=()
if ((package_count)); then
    printf '%s\\n' '<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>' > "$scratch/NuGet.Config"
    restore_args=(-p:RestoreSources="$scratch/feed" -p:RestoreConfigFile="$scratch/NuGet.Config")
fi
rid="$("$dotnet" msbuild "$scratch/work/$1" -nologo -getProperty:NETCoreSdkRuntimeIdentifier)"
rid="${rid%$'\\r'}"
version="$("$dotnet" msbuild "$scratch/work/$1" -nologo -getProperty:BundledNETCoreAppPackageVersion)"
version="${version%$'\\r'}"
case "$rid" in
    win-x64|win-arm64) suffix=.exe ;;
    *) suffix= ;;
esac
for project in "$@"; do
    tool="$(basename "$project" .csproj)"
    "$dotnet" publish "$scratch/work/$project" -c Release -r "$rid" \\
        --artifacts-path "$scratch/build" -o "$scratch/$tool" \\
        -p:PublishAot=true -p:DebugType=None -p:UseSharedCompilation=false \\
        -p:NuGetAudit=false ${restore_args[@]+"${restore_args[@]}"}
    cp "$scratch/$tool/$tool$suffix" "$output/bin/"
done
printf '%s\\n' "$rid" > "$output/RID"
for license in "${licenses[@]}"; do
    cp "$license" "$output/licenses/"
done
cp "$DOTNET_ROOT/LICENSE.txt" "$output/licenses/dotnet.txt"
cp "$DOTNET_ROOT/ThirdPartyNotices.txt" "$output/licenses/dotnet-notices.txt"
pack="$NUGET_PACKAGES/microsoft.netcore.app.runtime.nativeaot.$rid/$version"
cp "$pack/LICENSE.TXT" "$output/licenses/runtime.txt"
cp "$pack/THIRD-PARTY-NOTICES.TXT" "$output/licenses/runtime-notices.txt"
""",
        # Native AOT requires the host compiler and linker. The default feed
        # also resolves packages online, so the bundle is local and uncached.
        execution_requirements = {"no-remote": "1", "no-cache": "1", "block-network" if packages else "requires-network": "1"},
        mnemonic = "MSBuildNativeToolsPublish",
    )
    _metadata(
        ctx,
        arguments = ["checksums", sums.path, binaries.path],
        inputs = [binaries],
        outputs = [sums],
        mnemonic = "MSBuildNativeToolChecksums",
    )

    # Keep only executables at the archive root with executable mode.
    return _mapped_files({".": binaries, licenses.basename: licenses, rid.basename: rid, sums.basename: sums})

_native_tools_publish = rule(
    implementation = _native_tools_publish_impl,
    attrs = _METADATA | {
        "license_files": attr.label_list(allow_files = True, mandatory = True),
        "packages": attr.label(allow_files = [".nupkg"]),
        "projects": attr.label_list(allow_files = [".csproj"], mandatory = True),
        "srcs": attr.label_list(allow_files = True, mandatory = True),
    },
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
    if ctx.attr.native:
        files = ctx.attr.native[PackageFilesInfo].dest_src_map
        arguments = ["native", output.path, ctx.files.archives[0].path] + [
            files[name].path
            for name in ["RID", ".", "licenses", "SHA256SUMS"]
        ]
    _metadata(
        ctx,
        arguments = arguments,
        inputs = ctx.files.archives + ctx.files.native,
        outputs = [output],
        mnemonic = "MSBuildReleaseChecksums",
    )
    return [DefaultInfo(files = depset([output]))]

_release_bundle = rule(
    implementation = _release_bundle_impl,
    attrs = _METADATA | {
        "archives": attr.label_list(mandatory = True),
        "native": attr.label(providers = [PackageFilesInfo]),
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

def native_tools_bundle(name, tags = [], **kwargs):
    """Publish the host executables and package them alongside their licenses.

    Args:
        name: Directory with loose tools, checksums and the RID-named archive.
        tags: Tags for the bundle and intermediate targets.
        **kwargs: Native AOT publisher inputs.
    """
    _native_tools_publish(name = name + "_publish", tags = tags, **kwargs)
    pkg_tar(
        name = name + "_archive",
        srcs = [":" + name + "_publish"],
        modes = {".": "0755"},
        tags = tags,
        **_TAR,
    )
    _release_bundle(
        name = name,
        archives = [":" + name + "_archive"],
        native = ":" + name + "_publish",
        tags = tags,
    )

    # Publishing requires the host linker and Native AOT packages.
    _bundle_test(name + "_bundle_test", name, "check-native", tags = tags)
