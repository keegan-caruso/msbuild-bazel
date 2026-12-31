"""Assemble and bind a declared native compiler tree for MSBuild actions."""

load("//msbuild/private:native_tools.bzl", "ARTIFACT_TOOLCHAINS", "artifact_action")

SEALED_TOOLCHAIN_SYMLINKS = {
    "etc/localtime": "usr/share/zoneinfo/Etc/UTC",
    "usr/bin/sh": "usr/bin/bash",
    "usr/bin/cc": "usr/bin/gcc",
    "usr/bin/c++": "usr/bin/g++",
    "usr/bin/awk": "usr/bin/mawk",
    "usr/bin/clang": "usr/bin/clang-22",
    "usr/bin/clang++": "usr/bin/clang++-22",
    "usr/bin/clang-cpp": "usr/bin/clang-cpp-22",
    "usr/bin/lld": "usr/bin/lld-22",
    "usr/bin/ld.lld": "usr/bin/ld.lld-22",
    "usr/bin/llvm-ar": "usr/bin/llvm-ar-22",
    "usr/bin/llvm-nm": "usr/bin/llvm-nm-22",
    "usr/bin/llvm-objcopy": "usr/bin/llvm-objcopy-22",
    "usr/bin/llvm-objdump": "usr/bin/llvm-objdump-22",
    "usr/bin/llvm-ranlib": "usr/bin/llvm-ranlib-22",
    "usr/bin/llvm-readelf": "usr/bin/llvm-readelf-22",
    "usr/bin/llvm-strip": "usr/bin/llvm-strip-22",
    "usr/bin/llvm-config": "usr/bin/llvm-config-22",
    "usr/bin/llvm-profdata": "usr/bin/llvm-profdata-22",
    "usr/sbin/rmt": "usr/sbin/rmt-tar",
}

SEALED_TOOLCHAIN_EXCLUDE_PREFIXES = [
    "usr/share/locale",
    "usr/share/man",
    "usr/share/info",
    "usr/share/doc",
]

def _package_name(package):
    return package["name"]

def _native_toolchain_packages(ctx):
    root = ctx.actions.declare_directory(ctx.label.name + ".root")
    bundle = ctx.actions.declare_file(ctx.label.name + ".tar") if ctx.attr.archive else None
    packages = []
    archives = []
    for target, digest in ctx.attr.packages.items():
        files = target[DefaultInfo].files.to_list()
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
    symlinks = dict(SEALED_TOOLCHAIN_SYMLINKS) if ctx.attr.sealed_defaults else {}
    symlinks.update(ctx.attr.symlinks)
    exclude_prefixes = (list(SEALED_TOOLCHAIN_EXCLUDE_PREFIXES) if ctx.attr.sealed_defaults else []) + list(ctx.attr.exclude_prefixes)
    payload = {
        "packages": packages,
        "manifest": ctx.file.manifest.path if ctx.file.manifest else None,
        "symlinks": symlinks,
        "excludePrefixes": exclude_prefixes,
    }

    # Each output group can run independently. Recovered tree artifacts can
    # lose empty directories, including directories targeted by relative links.
    inputs = archives + ctx.files.manifest
    _assemble(ctx, root, inputs, dict(payload, output = root.path), "MSBuildNativeToolchainPackages")
    if bundle:
        payload["archive"] = bundle.path
        if ctx.attr.archive_symlinks:
            payload["archiveSymlinks"] = ctx.attr.archive_symlinks
        if ctx.attr.archive_empty_dirs:
            payload["archiveEmptyDirs"] = ctx.attr.archive_empty_dirs
        if ctx.attr.archive_files:
            payload["archiveFiles"] = ctx.attr.archive_files
        if ctx.attr.ca_certificates_bundle:
            payload["caCertificatesBundle"] = ctx.attr.ca_certificates_bundle
        _assemble(ctx, bundle, inputs, payload, "MSBuildNativeToolchainArchive")
    elif ctx.attr.archive_symlinks or ctx.attr.archive_empty_dirs or ctx.attr.archive_files or ctx.attr.ca_certificates_bundle:
        fail("Native toolchain archive extras require archive output")
    return [DefaultInfo(files = depset([root])), OutputGroupInfo(archive = depset([bundle] if bundle else []))]

def _assemble(ctx, output, inputs, payload, mnemonic):
    request = ctx.actions.declare_file(output.basename + ".json", sibling = output)
    env = {}
    if ctx.files._deb_decoder:
        env["RULES_MSBUILD_DEB_DECODER"] = ctx.files._deb_decoder[0].path
    ctx.actions.write(request, json.encode(payload))
    artifact_action(
        ctx,
        arguments = ["native-toolchain-packages", request.path],
        inputs = inputs + [request],
        # Released v0.1.1 still invokes host dpkg-deb and ignores archive extras.
        mode = "managed",
        extra_tools = ctx.files._deb_decoder,
        outputs = [output],
        mnemonic = mnemonic,
        env = env,
        execution_requirements = {"block-network": "1"},
    )

_PACKAGE_ATTRS = {
    "_deb_decoder": attr.label(default = Label("//msbuild/private:deb_decoder"), cfg = "exec"),
    "packages": attr.label_keyed_string_dict(allow_files = [".deb"], mandatory = True),
    "manifest": attr.label(allow_single_file = True, doc = "Optional sorted file selection. Omit to retain all package files under usr and etc."),
    "symlinks": attr.string_dict(doc = "Explicit post-install aliases, with both paths relative to the toolchain root."),
    "exclude_prefixes": attr.string_list(doc = "Directories omitted from complete-package assembly; incompatible with manifest."),
    "sealed_defaults": attr.bool(doc = "Apply the default compiler symlinks and documentation exclusions."),
    "archive": attr.bool(doc = "Also expose a deterministic, link-preserving tar in the archive output group."),
    "archive_symlinks": attr.string_dict(doc = "Extra symlinks emitted only into the tar archive stream (never into the extracted root)."),
    "archive_empty_dirs": attr.string_list(doc = "Empty mount directories emitted only into the tar archive stream."),
    "archive_files": attr.string_dict(doc = "Synthesized UTF-8 text files emitted only into the tar archive stream."),
    "ca_certificates_bundle": attr.string(doc = "Optional tar archive path for the sorted concatenation of usr/share/ca-certificates/**/*.crt."),
}

msbuild_native_toolchain_packages = rule(
    implementation = _native_toolchain_packages,
    attrs = _PACKAGE_ATTRS,
    toolchains = ARTIFACT_TOOLCHAINS,
)

def _native_toolchain(ctx):
    files = ctx.attr.root[DefaultInfo].files
    entries = ctx.files.root
    if len(entries) == 1 and entries[0].is_directory:
        tree = entries[0]
        return [platform_common.ToolchainInfo(root = tree, root_path = tree.path, files = files)]

    # A fetched archive is a set of declared source files, never a host path.
    repo = ctx.attr.root.label.workspace_root
    prefix = repo + "/root"
    if not repo or not entries or any([not f.is_source or not f.path.startswith(prefix + "/") for f in entries]):
        fail("Native toolchain requires a tree artifact or native_toolchain_archive :files")

    # Empty archive directories do not survive filegroup expansion.
    for directory in ["usr", "etc"]:
        if not any([f.path.startswith(prefix + "/" + directory + "/") for f in entries]):
            fail("Native toolchain must declare files in usr and etc")
    return [platform_common.ToolchainInfo(root = None, root_path = prefix, files = files)]

msbuild_native_toolchain = rule(
    implementation = _native_toolchain,
    attrs = {"root": attr.label(cfg = "exec", mandatory = True)},
)
