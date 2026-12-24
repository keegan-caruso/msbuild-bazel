"""Assemble and bind a declared native compiler tree for MSBuild actions."""

load("//msbuild/private:native_tools.bzl", "NATIVE_TOOLS", "artifact_action")
load(":paths.bzl", _TOOLCHAIN = "TOOLCHAIN")

def _native_toolchain_archive(ctx):
    root = ctx.actions.declare_directory(ctx.label.name + ".root")
    request = ctx.actions.declare_file(ctx.label.name + ".json")
    ctx.actions.write(request, json.encode({
        "archive": ctx.file.archive.path,
        "archiveSha256": ctx.attr.archive_sha256,
        "output": root.path,
    }))
    artifact_action(
        ctx,
        arguments = ["native-toolchain", request.path],
        inputs = [ctx.file.archive, request],
        outputs = [root],
        mnemonic = "MSBuildNativeToolchainExtract",
        env = {"LANG": "en_US.UTF-8"},
        execution_requirements = {"block-network": "1"},
    )
    return [DefaultInfo(files = depset([root]))]

msbuild_native_toolchain_archive = rule(
    implementation = _native_toolchain_archive,
    attrs = {
        "archive": attr.label(allow_single_file = [".tar.gz"], mandatory = True),
        "archive_sha256": attr.string(mandatory = True),
    },
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN],
)

def _package_name(package):
    return package["name"]

def _native_toolchain_packages(ctx):
    root = ctx.actions.declare_directory(ctx.label.name + ".root")
    bundle = ctx.actions.declare_file(ctx.label.name + ".tar") if ctx.attr.archive else None
    request = ctx.actions.declare_file(ctx.label.name + ".json")
    packages = []
    archives = []
    for target, digest in ctx.attr.packages.items():
        files = target.files.to_list()
        if len(files) != 1 or not files[0].basename.endswith(".deb"):
            fail("Each native toolchain package must provide one .deb file")
        archive = files[0]
        name = archive.basename[:-4]
        packages.append({
            "name": name,
            "archive": archive.path,
            "sha256": digest,
            "licensePath": "usr/share/doc/" + name + "/copyright",
        })
        archives.append(archive)
    packages = sorted(packages, key = _package_name)
    ctx.actions.write(request, json.encode({
        "packages": packages,
        "manifest": ctx.file.manifest.path if ctx.file.manifest else None,
        "symlinks": ctx.attr.symlinks,
        "excludePrefixes": ctx.attr.exclude_prefixes,
        "archive": bundle.path if bundle else None,
        "output": root.path,
    }))
    artifact_action(
        ctx,
        arguments = ["native-toolchain-packages", request.path],
        inputs = archives + ctx.files.manifest + [request],
        outputs = [root] + ([bundle] if bundle else []),
        mnemonic = "MSBuildNativeToolchainPackages",
        env = {"LANG": "en_US.UTF-8"},
        # dpkg-deb comes from the qualified Ubuntu build image, not a declared tool.
        # Disk cache recovery can drop empty directories referenced by package
        # symlinks. Reassemble the link-preserving bundle before using the SDK.
        execution_requirements = {"block-network": "1", "no-remote": "1"} | ({"no-cache": "1"} if bundle else {}),
    )
    return [DefaultInfo(files = depset([root])), OutputGroupInfo(archive = depset([bundle] if bundle else []))]

_PACKAGE_ATTRS = {
    "packages": attr.label_keyed_string_dict(allow_files = [".deb"], mandatory = True),
    "manifest": attr.label(allow_single_file = True, doc = "Optional sorted file selection. Omit to retain all package files under usr and etc."),
    "symlinks": attr.string_dict(doc = "Explicit post-install aliases, with both paths relative to the toolchain root."),
    "exclude_prefixes": attr.string_list(doc = "Directories omitted from complete-package assembly; incompatible with manifest."),
    "archive": attr.bool(doc = "Also expose a deterministic, link-preserving tar in the archive output group."),
}

msbuild_native_toolchain_packages = rule(
    implementation = _native_toolchain_packages,
    attrs = _PACKAGE_ATTRS,
    toolchains = [NATIVE_TOOLS, _TOOLCHAIN],
)

# The source SDK depends on this action. Resolving the managed fallback
# here would depend on that same SDK, so require the native helper.
bootstrap_native_packages = rule(
    implementation = _native_toolchain_packages,
    attrs = _PACKAGE_ATTRS,
    toolchains = [Label("//msbuild:native_tools_type")],
)

def _native_toolchain(ctx):
    if not ctx.file.root.is_directory:
        fail("Native toolchain root must be a single tree artifact")
    return [platform_common.ToolchainInfo(root = ctx.file.root)]

msbuild_native_toolchain = rule(
    implementation = _native_toolchain,
    attrs = {"root": attr.label(allow_single_file = True, cfg = "exec", mandatory = True)},
)
